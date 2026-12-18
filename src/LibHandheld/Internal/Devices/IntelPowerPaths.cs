using LibHandheld.Contracts;
using LibHandheld.Internal.Capabilities;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Services;
using LibHandheld.Internal.Transports;
using LibHandheld.Internal.Windows;

namespace LibHandheld.Internal.Devices;

/// <summary>Which hardware path carries an Intel handheld's PL1/PL2.</summary>
internal enum IntelPowerPath
{
    /// <summary>The model's own firmware interface (WMI, EC); the CPU registers stay as firmware set them.</summary>
    Firmware,

    /// <summary>MSR 0x610 through the signed PawnIO IntelMSR module.</summary>
    PawnIo,

    /// <summary>
    ///     PL1/PL2 requested from Intel's IPF over its elevated client session; IPF itself applies them, so
    ///     its service stays running and Memory Integrity can stay on.
    /// </summary>
    Ipf
}

/// <summary>The user's Intel power-path choice and the Intel policy-service guard.</summary>
/// <remarks>
///     The owning power service keeps its own firmware and MSR writes and asks this which to use. This owns
///     Intel's IPF/DTT policy service with a firmware-bound recovery record. On the Atlas IPF lowered MCHBAR
///     PL1 every few seconds and pulled sustained power to 35 W (2026-10-31), and PawnIO cannot write that
///     mirror. IPF is therefore disabled and stopped while the PawnIO path is selected, and on the firmware
///     path too where the model asks for it, and restored otherwise or when ownership ends. The offered
///     paths are decided once, at first acquisition.
/// </remarks>
/// <param name="journal">Holds the policy service's firmware-bound original.</param>
/// <param name="serviceId">The owning power service, which names the recovery record and log lines.</param>
/// <param name="hasFirmware">Whether the model has its own firmware power path.</param>
/// <param name="policyOffOnFirmware">Whether IPF also stays off on the firmware path (the Atlas EC path).</param>
/// <param name="preferIpf">Whether IPF is the default path where it is installed (the Atlas).</param>
internal sealed class IntelPowerPaths(
    DeviceRecoveryJournal journal,
    string serviceId,
    bool hasFirmware,
    bool policyOffOnFirmware = false,
    bool preferIpf = false)
{
    internal const string FirmwareChoice = "firmware";
    internal const string PawnIoChoice = "pawnio";
    internal const string IpfChoice = "ipf";

    // A reading this far below the request means a lower request governs (IPF arbitrates lowest-wins).
    private const double ReadBackTolerance = 1.0;

    private static readonly string[] PolicyServices = ["ipfsvc", "esifsvc"];

    /// <summary>How long IPF's TCPU participant must stay unchanged before a dropped request is sent again.</summary>
    /// <remarks>After a wake IPF destroyed and created it again 13 times within 12 s (Atlas 7, 2026-11-29).</remarks>
    internal static readonly TimeSpan ResendSettle = TimeSpan.FromSeconds(2);

    /// <summary>How long a re-send on a live session may take before the pass gives up and keeps the pair.</summary>
    internal static readonly TimeSpan ResendTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long after a write IPF's own reading of the limits is logged.</summary>
    internal static readonly TimeSpan ReadBackDelay = TimeSpan.FromSeconds(5);

    /// <summary>The Service Control Manager seam; the test assembly replaces it so no fixture touches real services.</summary>
    internal static IIntelPolicyControl PolicyControl { get; set; } = new WindowsIntelPolicyControl();
    private readonly string _policyRecoveryId = serviceId + ".intel-policy";
    private IReadOnlyList<string>? _choices;
    private bool _policyRestartReported;
    private IIntelIpfSession? _ipf;

    // The last pair IPF accepted, kept until it is withdrawn, to send again after IPF drops it.
    private IpfRequest? _request;
    private bool _readBackArmed;
    private long? _readBackFrom;

    /// <summary>The clock for the re-send and read-back delays; the test assembly replaces it.</summary>
    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Opens the IPF session; the test assembly replaces it so no fixture loads Intel's library.</summary>
    internal static Func<CancellationToken, IIntelIpfSession>? OpenIpf { get; set; } = IntelIpfTransport.Open;

    /// <summary>Whether IPF's client library is installed; the test assembly replaces it.</summary>
    internal static Func<bool> IpfPresent { get; set; } = IntelIpfTransport.Present;

    /// <summary>The selected path; the default is Firmware where the model has one, otherwise PawnIO.</summary>
    internal IntelPowerPath Selected { get; private set; } = hasFirmware ? IntelPowerPath.Firmware : IntelPowerPath.PawnIo;

    /// <summary>Whether the PawnIO MSR path is selected.</summary>
    internal bool Direct => Selected == IntelPowerPath.PawnIo;

    /// <summary>Whether IPF carries the limits.</summary>
    internal bool ViaIpf => Selected == IntelPowerPath.Ipf;

    // IPF must run for its own path; it stays off on PawnIO, and on Firmware where the model asks.
    private bool PolicyOff => Direct || (Selected == IntelPowerPath.Firmware && policyOffOnFirmware);

    /// <summary>The path choice, fixed at first acquisition; null before it or when only one path exists.</summary>
    internal CapabilityDescriptor? Descriptor { get; private set; }

    internal bool HasUnrestored => journal.HasUnrestoredMutation(_policyRecoveryId);

    /// <summary>Fixes the offered paths on first acquisition.</summary>
    /// <param name="pawnIo">Whether the MSR transport opened.</param>
    internal void Acquire(bool pawnIo)
    {
        if (_choices is null)
        {
            List<string> choices = [];
            if (hasFirmware)
            {
                choices.Add(FirmwareChoice);
            }

            if (pawnIo)
            {
                choices.Add(PawnIoChoice);
            }

            if (IpfPresent() && PolicyControl.Read("ipfsvc") is not null)
            {
                choices.Add(IpfChoice);
            }

            _choices = choices;
            Descriptor = choices.Count > 1
                ? CapabilityDescriptors.Choice(CapabilityIds.PowerBackend, CapabilityRole.PowerBackend,
                    CapabilityDescriptors.Label("Power limit path"), CapabilityDescriptors.Choices(choices),
                    read: true, write: true) with { ProfileScope = CapabilityProfileScope.GlobalOnly }
                : null;
            DeviceTrace.Change(serviceId, "power-path", $"Power paths offered: {string.Join(", ", choices)}.");
            if (preferIpf && choices.Contains(IpfChoice))
            {
                // The model's default where IPF is installed; a saved choice still replaces it.
                Selected = IntelPowerPath.Ipf;
            }
        }

        if (!Offered(Selected))
        {
            Selected = Fallback;
        }
    }

    private IntelPowerPath Fallback => hasFirmware ? IntelPowerPath.Firmware : IntelPowerPath.PawnIo;

    /// <summary>Requests PL1/PL2 from IPF; sent once, never retried.</summary>
    /// <remarks>
    ///     A failed request closes the session, so the next write starts from a fresh one. An accepted pair
    ///     is remembered with the session's domain generation, read before the write so that a rebuild
    ///     racing it still counts as one after it.
    /// </remarks>
    internal void WriteIpf(int sustainedWatts, int boostWatts)
    {
        var ipf = _ipf ?? throw new InvalidOperationException("The IPF session is not open.");
        var generation = ipf.DomainGeneration;
        try
        {
            ipf.WriteLimits(sustainedWatts, boostWatts);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DeviceTrace.Warn(serviceId, $"IPF refused the power limits: {exception.Message}");
            CloseIpf();
            throw;
        }

        _request = new IpfRequest(sustainedWatts, boostWatts, ipf, generation);
        if (_readBackArmed)
        {
            _readBackArmed = false;
            _readBackFrom = Time.GetTimestamp();
        }
    }

    /// <summary>Requests PL1/PL2 from IPF, opening a new session once if IPF no longer knows this one.</summary>
    /// <remarks>Only a request IPF refused before applying anything is sent again.</remarks>
    /// <param name="sustainedWatts">PL1 in watts.</param>
    /// <param name="boostWatts">PL2 in watts.</param>
    /// <param name="token">The caller's deadline, which also ends the wait for a new session.</param>
    internal async ValueTask WriteIpfAsync(int sustainedWatts, int boostWatts, CancellationToken token)
    {
        try
        {
            WriteIpf(sustainedWatts, boostWatts);
        }
        catch (IntelIpfStaleSessionException)
        {
            await EnsureIpfAsync(token).ConfigureAwait(false);
            WriteIpf(sustainedWatts, boostWatts);
        }
    }

    /// <summary>Opens the IPF session if it is not open or the server has closed it; nothing is written.</summary>
    /// <param name="token">The caller's deadline, which also ends the wait for the server.</param>
    internal async ValueTask EnsureIpfAsync(CancellationToken token)
    {
        if (_ipf is { Alive: false })
        {
            // The server already dropped this session's request; the remembered pair stays for a re-send.
            _ipf.Dispose();
            _ipf = null;
        }

        if (_ipf is null)
        {
            await WaitForPolicyAsync(token).ConfigureAwait(false);
            _ipf = (OpenIpf ?? throw new InvalidOperationException("No IPF session opener."))(token);
            DeviceTrace.Change(serviceId, "power-path", "IPF elevated session open; IPF applies the power limits.");
        }
    }

    /// <summary>Withdraws WSGM's IPF request and closes the session; IPF's own policy value applies again.</summary>
    /// <remarks>The withdrawn pair is forgotten, so it is never sent again.</remarks>
    internal void CloseIpf()
    {
        _ipf?.Dispose();
        _ipf = null;
        _request = null;
        _readBackFrom = null;
    }

    /// <summary>Closes the IPF session, then restores the policy service, when ownership ends.</summary>
    internal ValueTask ReleaseAsync(string firmware, CancellationToken token)
    {
        CloseIpf();
        return RestoreAsync(firmware, token);
    }

    internal CapabilityState State(bool owned, CapabilityReason? reason)
    {
        return ProviderControls.State(CapabilityIds.PowerBackend, owned, CapabilityValue.Choice(Name(Selected)),
            DateTimeOffset.UtcNow, reason);
    }

    /// <summary>Parses a requested choice that this model offers.</summary>
    internal bool TryParse(CapabilityCommand command, out IntelPowerPath path)
    {
        path = command.RequestedValue?.ChoiceValue switch
        {
            FirmwareChoice => IntelPowerPath.Firmware,
            PawnIoChoice => IntelPowerPath.PawnIo,
            IpfChoice => IntelPowerPath.Ipf,
            _ => (IntelPowerPath)(-1)
        };
        return Offered(path);
    }

    /// <summary>Switches path and turns the policy service off or back on for it.</summary>
    /// <remarks>The caller restores or re-applies its own MSR and firmware limits for the new path.</remarks>
    /// <remarks>A failed IPF session open returns to the previous path and its policy state, then rethrows.</remarks>
    internal async ValueTask SelectAsync(IntelPowerPath path, string firmware, CancellationToken token)
    {
        var previous = Selected;
        if (path != IntelPowerPath.Ipf)
        {
            CloseIpf();
        }

        Selected = path;
        try
        {
            await ApplyAsync(firmware, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (path == IntelPowerPath.Ipf && exception is not OutOfMemoryException)
        {
            DeviceTrace.Warn(serviceId, $"IPF power path unavailable, keeping {Name(previous)}: {exception.Message}");
            // Finish the revert even when the command's deadline cancelled the open.
            Selected = previous;
            await ApplyAsync(firmware, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        DeviceTrace.Change(serviceId, "power-path", $"Power limit path: {Name(path)}.");
    }

    /// <summary>Puts the selected path's policy-service state in place after acquisition.</summary>
    /// <remarks>
    ///     The IPF session is not opened here: on a wake it was kept across the standby, and otherwise the
    ///     first write opens it. Connecting can take the server seconds after a standby, which outran the
    ///     resume deadline and restarted the whole device cycle, so a slow or failed open now costs only
    ///     that write and never changes the path or stops ipfsvc.
    /// </remarks>
    internal ValueTask ResumeAsync(string firmware, CancellationToken token)
    {
        // The first IPF write of each acquisition, a wake included, is read back once.
        _readBackArmed = true;
        return ApplyPolicyAsync(firmware, token);
    }

    private async ValueTask ApplyAsync(string firmware, CancellationToken token)
    {
        await ApplyPolicyAsync(firmware, token).ConfigureAwait(false);
        if (ViaIpf)
        {
            await EnsureIpfAsync(token).ConfigureAwait(false);
        }
    }

    private async ValueTask ApplyPolicyAsync(string firmware, CancellationToken token)
    {
        if (PolicyOff)
        {
            await DisablePolicyAsync(firmware, token).ConfigureAwait(false);
            return;
        }

        await RestoreAsync(firmware, token).ConfigureAwait(false);
    }

    // A restored ipfsvc takes a few seconds before its elevated listener accepts a session.
    private static async ValueTask WaitForPolicyAsync(CancellationToken token)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!PolicyControl.IsRunning("ipfsvc"))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new IOException("ipfsvc did not start, so IPF cannot apply the power limits.");
            }

            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the policy service off while the selected path needs it off; logs a restart once.</summary>
    private void KeepPolicyOff()
    {
        if (!PolicyOff)
        {
            return;
        }

        foreach (var name in PolicyServices)
        {
            try
            {
                if (PolicyControl.IsRunning(name))
                {
                    if (!_policyRestartReported)
                    {
                        _policyRestartReported = true;
                        DeviceTrace.Warn(serviceId, $"{name} was started again while WSGM owns the power limits; stopping it.");
                    }

                    PolicyControl.Stop(name);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DeviceTrace.Warn(serviceId, $"{name} could not be kept off: {exception.Message}");
            }
        }
    }

    /// <summary>
    ///     The owner's periodic pass: keeps the policy service off where the path needs it, sends the
    ///     accepted IPF pair again once if IPF dropped it, and logs a due read-back.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Every owner calls it from its own refresh (the Acer power service, the Claw's direct power
    ///         service and the profiled Intel power service), so the IPF path holds its request on any
    ///         Intel handheld. Only an IPF path does anything beyond the policy check.
    ///     </para>
    ///     <para>
    ///         IPF frees every client's RAPL request when it destroys the TCPU participant and starts the
    ///         new one with none (EsifArbCtx_Destroy, EsifArbCtx_Create in esif_uf_arbmgr.c); destroying the
    ///         app drops its requests too (EsifArbMgr_RemoveApp). Nothing is applied again for the client.
    ///         After a wake on 2026-11-29 an Atlas 7 logged IPF destroying and creating TCPU again 13 times
    ///         within 12 s of WSGM's last write, and WSGM never sent the pair again while it went on
    ///         publishing it as applied.
    ///     </para>
    ///     <para>
    ///         This does not repeat an uncertain write: the earlier write was acknowledged, and IPF deleted
    ///         that request together with the participant or app. The pair is sent once, after the
    ///         participant has stayed unchanged for <see cref="ResendSettle" />, through the same live
    ///         session and within <see cref="ResendTimeout" />. A session the server closed is not reopened
    ///         here, because opening one can wait 30 s for ipfsvc and AppCreate under the command gate; the
    ///         pair is forgotten and the next command opens a session. A failed re-send closes the session and
    ///         forgets the pair too. A re-send cancelled by the refresh's own deadline keeps the pair for the
    ///         next pass. A withdrawn pair (release, path change, a standby that closed the session) is
    ///         forgotten and never sent.
    ///     </para>
    /// </remarks>
    /// <param name="token">The refresh's deadline.</param>
    internal async ValueTask RefreshAsync(CancellationToken token)
    {
        KeepPolicyOff();
        if (!ViaIpf || _request is not { } request)
        {
            return;
        }

        if (Dropped(request))
        {
            // A reading now would show IPF without WSGM's request; a re-send schedules its own read-back.
            await ResendAsync(request, token).ConfigureAwait(false);
            return;
        }

        ReadBackIfDue();
    }

    private bool Dropped(IpfRequest request)
    {
        return !ReferenceEquals(_ipf, request.Session) || !request.Session.Alive
                                                       || request.Session.DomainGeneration != request.Generation;
    }

    private async ValueTask ResendAsync(IpfRequest request, CancellationToken token)
    {
        var alive = ReferenceEquals(_ipf, request.Session) && request.Session.Alive;
        if (!alive)
        {
            // Reopening waits for ipfsvc and the server's AppCreate (up to 30 s) and would hold the device
            // command gate on the observation pass; the next power command opens a session instead.
            if (ReferenceEquals(_ipf, request.Session))
            {
                CloseIpf();
            }

            _request = null;
            DeviceTrace.Warn(serviceId, $"IPF closed WSGM's session and dropped its {request.Sustained}/{request.Boost} W "
                                        + "request; the next power change sends the limits again.");
            return;
        }

        if (request.Session.SinceDomainChange < ResendSettle)
        {
            // IPF is still rebuilding the participant; the next pass sends the pair once it settles.
            return;
        }

        try
        {
            // A live session answers at once; the bound keeps a stalled server off the command gate.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
            bounded.CancelAfter(ResendTimeout);
            await WriteIpfAsync(request.Sustained, request.Boost, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                          && exception is not OperationCanceledException)
        {
            // WriteIpf already closed a session that refused it; a session that would not open is dropped too.
            CloseIpf();
            DeviceTrace.Warn(serviceId,
                $"IPF dropped WSGM's {request.Sustained}/{request.Boost} W request and did not take it again: "
                + $"{exception.Message} The next power change sends the limits again.");
            return;
        }

        DeviceTrace.Info(serviceId, $"IPF rebuilt its CPU domain; sent {request.Sustained}/{request.Boost} W again.");
        _readBackFrom = Time.GetTimestamp();
    }

    /// <summary>Logs IPF's own reading of the limits once after a write; it never changes a command's result.</summary>
    /// <remarks>
    ///     A GET appears to reach the participant without arbitration (read from esif_uf_arbmgr.c, not yet
    ///     confirmed on hardware), so it should report the limit actually applied. A reading below the request
    ///     then means a lower request, Intel's own policy or another client's, governs.
    /// </remarks>
    private void ReadBackIfDue()
    {
        if (_readBackFrom is not { } from || Time.GetElapsedTime(from) < ReadBackDelay
                                         || _request is not { } request || _ipf is not { Alive: true } ipf
                                         || !ReferenceEquals(ipf, request.Session))
        {
            return;
        }

        _readBackFrom = null;
        CpuPowerLimits reported;
        try
        {
            reported = ipf.ReadLimits();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DeviceTrace.Info(serviceId, $"IPF read-back unavailable: {exception.Message}");
            return;
        }

        var text = $"Requested {request.Sustained}/{request.Boost} W; IPF reports "
                   + $"{reported.SustainedWatts:0.###}/{reported.BoostWatts:0.###} W.";
        if (reported.SustainedWatts < request.Sustained - ReadBackTolerance
            || reported.BoostWatts < request.Boost - ReadBackTolerance)
        {
            DeviceTrace.Warn(serviceId, text + " Something below WSGM's request may govern the CPU: another IPF client or Intel's own policy.");
            return;
        }

        DeviceTrace.Info(serviceId, text);
    }

    /// <summary>Restores the policy service for release or a firmware-bound reconcile.</summary>
    internal async ValueTask RestoreAsync(string firmware, CancellationToken token)
    {
        await journal.ReconcileAsync<IntelPolicyOriginal>(_policyRecoveryId, firmware, async (original, _) =>
        {
            foreach (var (name, service) in original.Services)
            {
                PolicyControl.Restore(name, new WindowsServiceState(service.StartType, service.Running));
            }

            await journal.MarkRestoredAsync(_policyRecoveryId, CancellationToken.None).ConfigureAwait(false);
            DeviceTrace.Change(serviceId, "intel-policy", $"Restored {string.Join(", ", original.Services.Keys)}.");
        }, token).ConfigureAwait(false);
    }

    internal static string Name(IntelPowerPath path)
    {
        return path switch
        {
            IntelPowerPath.Firmware => FirmwareChoice,
            IntelPowerPath.Ipf => IpfChoice,
            _ => PawnIoChoice
        };
    }

    /// <summary>Whether the IPF path is offered on this device.</summary>
    internal bool IpfOffered => Offered(IntelPowerPath.Ipf);

    private bool Offered(IntelPowerPath path)
    {
        return _choices is { } choices && Enum.IsDefined(path) && choices.Contains(Name(path));
    }

    private async ValueTask DisablePolicyAsync(string firmware, CancellationToken token)
    {
        var originals = new Dictionary<string, IntelPolicyServiceOriginal>();
        foreach (var name in PolicyServices)
        {
            if (PolicyControl.Read(name) is { } state)
            {
                originals[name] = new IntelPolicyServiceOriginal { StartType = state.StartType, Running = state.Running };
            }
        }

        if (originals.Count == 0)
        {
            return;
        }

        await journal.BeginAsync(_policyRecoveryId, firmware, new IntelPolicyOriginal { Services = originals }, token)
            .ConfigureAwait(false);
        foreach (var name in originals.Keys)
        {
            try
            {
                PolicyControl.DisableAndStop(name);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DeviceTrace.Warn(serviceId, $"{name} could not be disabled: {exception.Message}");
            }
        }

        _policyRestartReported = false;
        DeviceTrace.Change(serviceId, "intel-policy",
            $"Disabled and stopped {string.Join(", ", originals.Keys)} while WSGM owns the power limits.");
    }
}

/// <summary>A pair IPF accepted, the session it went through and that session's domain generation before it.</summary>
internal sealed record IpfRequest(int Sustained, int Boost, IIntelIpfSession Session, long Generation);

/// <summary>Start-type and run-state control of Intel's policy services.</summary>
internal interface IIntelPolicyControl
{
    WindowsServiceState? Read(string name);
    bool IsRunning(string name);
    void DisableAndStop(string name);
    void Stop(string name);
    void Restore(string name, WindowsServiceState original);
}

internal sealed class WindowsIntelPolicyControl : IIntelPolicyControl
{
    public WindowsServiceState? Read(string name) => WindowsServiceControl.Read(name);
    public bool IsRunning(string name) => WindowsServiceControl.IsRunning(name);
    public void DisableAndStop(string name) => WindowsServiceControl.DisableAndStop(name);
    public void Stop(string name) => WindowsServiceControl.Stop(name);
    public void Restore(string name, WindowsServiceState original) => WindowsServiceControl.Restore(name, original);
}

/// <summary>Firmware-bound original start type and run state of Intel's IPF/DTT policy services.</summary>
internal sealed record IntelPolicyOriginal
{
    public Dictionary<string, IntelPolicyServiceOriginal> Services { get; init; } = [];
}

internal sealed record IntelPolicyServiceOriginal
{
    public int StartType { get; init; }
    public bool Running { get; init; }
}
