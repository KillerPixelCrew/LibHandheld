using System.ComponentModel;
using LibHandheld.Contracts;
using LibHandheld.Internal.Capabilities;
using LibHandheld.Internal.Devices;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Services;

namespace LibHandheld.Families.Acer;

/// <summary>Owns the native rear-button reporting mode only while the host manages the controller.</summary>
/// <remarks>
///     XInput 1 plus rear Combination 1 makes the rear keys report 9A without Predator Sense
///     assignments; Macro mode 0 can otherwise consume rear presses. XInput is required because DInput
///     never reports front-key taps (2026-10-28 capture). The original pair is captured before command
///     24 and restored on release/suspend. This service exposes no user-facing mode control and never
///     saves controller ROM.
/// </remarks>
internal sealed class AcerControllerModeService(ProfiledFeatureContext context,
    IAcerLease<IAcerControllerModeTransport> lane) : ProfiledFeatureService("acer-controller-mode")
{
    private static readonly AcerControllerMode Managed = new(Gamepad: 1, RearKeys: 1);

    /// <summary>Observation passes, about ten seconds apart, that a passive start waits for a late lane.</summary>
    /// <remarks>A cold boot with Fast Startup can reach logon before the controller has enumerated.</remarks>
    internal const int LateLaneChecks = 18;

    private int _lateLaneChecks;
    private bool _lateLaneArrived;
    private IAcerControllerModeTransport? _transport;

    /// <summary>Creates the service over its own command lane, for fixtures and standalone use.</summary>
    internal AcerControllerModeService(ProfiledFeatureContext context, Func<IAcerControllerModeTransport?> open)
        : this(context, new AcerLease<IAcerControllerModeTransport>(open))
    {
    }

    internal override bool RequiresControllerOwnership => true;
    public override bool Suspendable => true;
    internal override IReadOnlyList<CapabilityDescriptor> Descriptors => [];
    internal override IReadOnlyList<CapabilityState> States => [];

    /// <inheritdoc />
    internal override bool AwaitsLateArrival => State == DeviceServiceState.Passive && _lateLaneChecks > 0;

    /// <inheritdoc />
    /// <remarks>
    ///     Opening the lease enumerates the vendor's collections without logging; a found lane is closed
    ///     again at once and acquisition opens it through the normal path. One line marks the arrival, and
    ///     one the end of the wait.
    /// </remarks>
    internal override async ValueTask<bool> LateArrivalAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_lateLaneChecks <= 0)
        {
            return false;
        }

        _lateLaneChecks--;
        if (lane.Acquire() is null)
        {
            if (_lateLaneChecks == 0)
            {
                DeviceTrace.Write(DeviceTraceLevel.Warn, ServiceId,
                    "The command lane did not appear after start; rear keys stay in the controller's own mode until the next start.");
            }

            return false;
        }

        await lane.ReleaseAsync().ConfigureAwait(false);
        _lateLaneArrived = true;
        DeviceTrace.Write(DeviceTraceLevel.Info, ServiceId,
            "The command lane appeared after start; acquiring the managed controller mode.");
        return true;
    }

    /// <summary>Reconciles any pending mode change, snapshots the actual pair and selects managed reporting if needed.</summary>
    /// <remarks>
    ///     An unresolved previous mutation prevents a new dispatch. The snapshot getter is necessary
    ///     recovery/topology data, not a readback gate on ordinary user settings. Already-managed modes
    ///     are left untouched and require no new recovery record.
    /// </remarks>
    public override async ValueTask<DeviceServiceResult> AcquireAsync(DeviceCycleContext<ProfiledCycleIdentity> cycle,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A lane that arrived late keeps the remaining budget, so a lane that keeps vanishing cannot
        // restart the wait indefinitely.
        var lateArrival = _lateLaneArrived;
        _lateLaneArrived = false;
        _transport = lane.Acquire();
        if (_transport is null)
        {
            if (!lateArrival)
            {
                _lateLaneChecks = LateLaneChecks;
            }

            // A firmware update or a mode Acer's software selected (Desktop, Offline) changes the product or
            // release this lane admits; the log has to show which, because a tester can only send wsgm.log.
            DeviceTrace.Write(DeviceTraceLevel.Warn, ServiceId,
                "No measured command lane (0502:F901 or F90A release 0100 or 0105, or 0502:F310 release 0100); Acer collections present: "
                + AcerControllerTransport.DescribePresent());
            return Set(DeviceServiceState.Passive, Missing("The measured Atlas controller mode lane is unavailable."));
        }

        var remainingChecks = lateArrival ? _lateLaneChecks : LateLaneChecks;
        _lateLaneChecks = 0;
        await context.Journal.ReconcileAsync<AcerControllerMode>(ServiceId, context.Firmware, RestoreAsync, token)
            .ConfigureAwait(false);
        if (context.Journal.HasUnrestoredMutation(ServiceId))
        {
            throw new IOException("The previous Atlas controller mode has not been restored; no new mode was dispatched.");
        }

        // The original topology/mode is recovery data. It is never inferred from a user profile.
        AcerControllerMode original;
        try
        {
            original = await _transport.ReadModeAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when ((exception is TimeoutException or IOException or Win32Exception)
                                          && !token.IsCancellationRequested)
        {
            // Just after power-on the lane enumerates before the controller answers query 26 (three
            // resumes from hibernation on a PA08-I51, 2026-11-18 to 11-24). Only the query was sent and
            // nothing is journaled, so the lane is closed and waited for like one that had not
            // enumerated; the next acquisition asks again and writes for the first time.
            await DisposeAsync().ConfigureAwait(false);
            _lateLaneChecks = remainingChecks;
            DeviceTrace.Write(DeviceTraceLevel.Warn, ServiceId, _lateLaneChecks > 0
                ? $"The command lane did not answer the mode query ({exception.Message}); asking again on a later observation."
                : $"The command lane did not answer the mode query ({exception.Message}); rear keys stay in the controller's own mode until the next start.");
            return Set(DeviceServiceState.Passive, Missing("The Atlas controller did not answer its mode query."));
        }

        if (original != Managed)
        {
            await context.Journal.BeginAsync(ServiceId, context.Firmware, original, token).ConfigureAwait(false);
            await _transport.WriteModeAsync(Managed, token).ConfigureAwait(false);
        }

        return Set(DeviceServiceState.Owned);
    }

    /// <summary>Writes the retained gamepad/rear pair once; the accepted write completes the restore.</summary>
    private async ValueTask RestoreAsync(AcerControllerMode original, CancellationToken token)
    {
        var transport = _transport!;
        await transport.WriteModeAsync(original, token).ConfigureAwait(false);
        await context.Journal.CompleteRestoreAsync(ServiceId,
            async ct => await transport.ReadModeAsync(ct).ConfigureAwait(false) == original, token).ConfigureAwait(false);
    }

    /// <summary>Restores the captured pair before closing the lane; an incomplete restore cannot become Idle.</summary>
    public override async ValueTask<DeviceServiceResult> ReleaseAsync(DeviceCycleContext<ProfiledCycleIdentity> cycle,
        CancellationToken token)
    {
        try
        {
            if (_transport is not null)
            {
                await context.Journal.ReconcileAsync<AcerControllerMode>(ServiceId, context.Firmware, RestoreAsync, token)
                    .ConfigureAwait(false);
            }

            return Set(context.Journal.HasUnrestoredMutation(ServiceId)
                ? DeviceServiceState.ReleasedUnverified : DeviceServiceState.Idle);
        }
        finally
        {
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Releases only its hold on the command lane; disposing alone does not restore controller mode.</summary>
    internal override async ValueTask DisposeAsync()
    {
        if (_transport is not null)
        {
            _transport = null;
            await lane.ReleaseAsync().ConfigureAwait(false);
        }
    }

    internal override ValueTask<CapabilityCommandResult> ExecuteAsync(CapabilityCommand command, string firmware,
        CancellationToken token)
    {
        return ValueTask.FromResult(CommandResults.Rejected(command, CapabilityReasonCode.PrerequisiteMissing,
            "Controller mode is owned by the input lifecycle, not a user setting."));
    }
}
