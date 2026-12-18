using LibHandheld.Families.Gpd;
using LibHandheld.Families.MsiClaw;
using LibHandheld.Families.MsiClaw.Tests.Fakes;
using LibHandheld.Internal.Capabilities;
using LibHandheld.Internal.Devices;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Services;
using LibHandheld.Internal.Transports;
using LibHandheld.Internal.Windows;
using LibHandheld.Testing;

namespace LibHandheld.Tests.Devices;

/// <summary>The IPF power path: offering, the policy service around it and the session lifetime.</summary>
public sealed class IntelPowerPathsTests : IDisposable
{
    private const string Firmware = "firmware";
    private readonly FakePolicy _policy = new();
    private readonly List<FakeSession> _sessions = [];
    private readonly IIntelPolicyControl _savedPolicy = IntelPowerPaths.PolicyControl;
    private readonly Func<bool> _savedPresent = IntelPowerPaths.IpfPresent;
    private readonly Func<CancellationToken, IIntelIpfSession>? _savedOpen = IntelPowerPaths.OpenIpf;
    private readonly TimeProvider _savedTime = IntelPowerPaths.Time;
    private readonly ManualClock _clock = new();
    private readonly List<DeviceLogEntry> _log = [];
    private bool _openFails;

    public IntelPowerPathsTests()
    {
        IntelPowerPaths.PolicyControl = _policy;
        IntelPowerPaths.IpfPresent = () => true;
        IntelPowerPaths.Time = _clock;
        DeviceTrace.Install(entry =>
        {
            lock (_log)
            {
                _log.Add(entry);
            }
        });
        IntelPowerPaths.OpenIpf = _ =>
        {
            if (_openFails)
            {
                throw new IOException("Ipc_SetAppIface failed with ESIF error 0x3EA.");
            }

            var session = new FakeSession();
            _sessions.Add(session);
            return session;
        };
    }

    public void Dispose()
    {
        IntelPowerPaths.PolicyControl = _savedPolicy;
        IntelPowerPaths.IpfPresent = _savedPresent;
        IntelPowerPaths.OpenIpf = _savedOpen;
        IntelPowerPaths.Time = _savedTime;
        DeviceTrace.Install(null);
    }

    [Fact]
    public async Task IpfIsOfferedOnlyWhenItsLibraryAndServiceExist()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var offered = new IntelPowerPaths(journal, "power", hasFirmware: true);
        offered.Acquire(pawnIo: true);
        Assert.Equal(["firmware", "pawnio", "ipf"], offered.Descriptor!.Choices.Select(choice => choice.Value));
        Assert.Equal("IPF", offered.Descriptor.Choices[2].Display.CustomText);

        IntelPowerPaths.IpfPresent = () => false;
        var absent = new IntelPowerPaths(journal, "power2", hasFirmware: true);
        absent.Acquire(pawnIo: true);
        Assert.Equal(["firmware", "pawnio"], absent.Descriptor!.Choices.Select(choice => choice.Value));
    }

    [Fact]
    public async Task IpfKeepsThePolicyServiceRunningAndOwnsOneSession()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true, policyOffOnFirmware: true);
        paths.Acquire(pawnIo: true);

        await paths.ResumeAsync(Firmware, CancellationToken.None);
        Assert.False(_policy.Running);

        await paths.SelectAsync(IntelPowerPath.Ipf, Firmware, CancellationToken.None);
        Assert.True(_policy.Running);
        Assert.True(paths.ViaIpf);
        Assert.False(paths.Direct);
        paths.WriteIpf(40, 45);
        Assert.Equal((40, 45), Assert.Single(_sessions).Written);

        await paths.SelectAsync(IntelPowerPath.PawnIo, Firmware, CancellationToken.None);
        Assert.True(_sessions[0].Disposed);
        Assert.False(_policy.Running);
        Assert.Throws<InvalidOperationException>(() => paths.WriteIpf(40, 45));
    }

    [Fact]
    public async Task AFailedSessionOpenReturnsToThePreviousPathAndItsPolicyState()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true);
        paths.Acquire(pawnIo: true);
        await paths.SelectAsync(IntelPowerPath.PawnIo, Firmware, CancellationToken.None);
        Assert.False(_policy.Running);

        _openFails = true;
        await Assert.ThrowsAsync<IOException>(() =>
            paths.SelectAsync(IntelPowerPath.Ipf, Firmware, CancellationToken.None).AsTask());

        Assert.Equal(IntelPowerPath.PawnIo, paths.Selected);
        Assert.False(_policy.Running);
        Assert.Empty(_sessions);
    }

    [Fact]
    public async Task ReleaseClosesTheSessionSoIpfDropsTheRequest()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true);
        paths.Acquire(pawnIo: true);
        await paths.SelectAsync(IntelPowerPath.Ipf, Firmware, CancellationToken.None);

        await paths.ReleaseAsync(Firmware, CancellationToken.None);

        Assert.True(Assert.Single(_sessions).Disposed);
        Assert.True(_policy.Running);
        Assert.False(paths.HasUnrestored);
    }

    [Fact]
    public async Task APreferredIpfIsTheDefaultAndAFailedOpenNeverLeavesItOrStopsTheService()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var preferred = new IntelPowerPaths(journal, "power", hasFirmware: true, policyOffOnFirmware: true,
            preferIpf: true);
        preferred.Acquire(pawnIo: true);
        Assert.Equal(IntelPowerPath.Ipf, preferred.Selected);
        await preferred.ResumeAsync(Firmware, CancellationToken.None);
        Assert.True(preferred.ViaIpf);
        Assert.Empty(_sessions);
        Assert.True(_policy.Running);

        _openFails = true;
        var broken = new IntelPowerPaths(journal, "power2", hasFirmware: true, policyOffOnFirmware: true,
            preferIpf: true);
        broken.Acquire(pawnIo: true);
        await broken.ResumeAsync(Firmware, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => broken.EnsureIpfAsync(CancellationToken.None).AsTask());
        Assert.True(broken.ViaIpf);
        Assert.True(_policy.Running);

        // The server came back: the next write opens a session on the same path.
        _openFails = false;
        await broken.EnsureIpfAsync(CancellationToken.None);
        broken.WriteIpf(20, 40);
        Assert.Equal((20, 40), Assert.Single(_sessions).Written);
    }

    [Fact]
    public async Task ASessionTheServerClosedIsReplacedAndARefusedWriteIsNotRepeated()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true, policyOffOnFirmware: true,
            preferIpf: true);
        paths.Acquire(pawnIo: true);
        await paths.EnsureIpfAsync(CancellationToken.None);
        await paths.EnsureIpfAsync(CancellationToken.None);
        var first = Assert.Single(_sessions);

        first.Alive = false;
        await paths.EnsureIpfAsync(CancellationToken.None);
        Assert.True(first.Disposed);
        Assert.Equal(2, _sessions.Count);

        var second = _sessions[1];
        second.RefuseWrites = true;
        Assert.Throws<IOException>(() => paths.WriteIpf(20, 40));
        Assert.Equal(1, second.WriteAttempts);
        Assert.True(second.Disposed);
        Assert.True(paths.ViaIpf);
    }

    [Fact]
    public async Task ARefusedStaleSessionIsReplacedAndTheWriteGoesThroughTheNewOne()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true, preferIpf: true);
        paths.Acquire(pawnIo: true);
        await paths.EnsureIpfAsync(CancellationToken.None);
        var stale = Assert.Single(_sessions);
        stale.Stale = true;

        await paths.WriteIpfAsync(20, 40, CancellationToken.None);

        Assert.Equal(1, stale.WriteAttempts);
        Assert.True(stale.Disposed);
        Assert.Equal(2, _sessions.Count);
        Assert.Equal((20, 40), _sessions[1].Written);
    }

    [Fact]
    public async Task AnUncertainFailureIsNotSentAgain()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, "power", hasFirmware: true, preferIpf: true);
        paths.Acquire(pawnIo: true);
        await paths.EnsureIpfAsync(CancellationToken.None);
        var session = Assert.Single(_sessions);
        session.RefuseWrites = true;

        await Assert.ThrowsAsync<IOException>(() => paths.WriteIpfAsync(20, 40, CancellationToken.None).AsTask());

        Assert.Equal(1, session.WriteAttempts);
        Assert.Single(_sessions);
    }

    [Fact]
    public async Task ARebuiltDomainSendsTheAcceptedPairOnceAfterItSettles()
    {
        using TemporaryDirectory directory = new();
        var (paths, session) = await WrittenAsync(directory, 30, 37);

        session.Rebuild(ago: TimeSpan.FromSeconds(1));
        await paths.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, session.WriteAttempts);

        session.SinceDomainChange = TimeSpan.FromSeconds(3);
        await paths.RefreshAsync(CancellationToken.None);
        await paths.RefreshAsync(CancellationToken.None);

        Assert.Equal(2, session.WriteAttempts);
        Assert.Equal((30, 37), session.Written);
        Assert.Single(_sessions);
        Assert.Contains(_log, entry => entry.Message == "IPF rebuilt its CPU domain; sent 30/37 W again.");
    }

    [Fact]
    public async Task SeveralRebuildsInsideTheSettleWindowSendThePairOnceAfterTheLast()
    {
        using TemporaryDirectory directory = new();
        var (paths, session) = await WrittenAsync(directory, 30, 37);

        for (var rebuild = 0; rebuild < 13; rebuild++)
        {
            session.Rebuild(ago: TimeSpan.FromMilliseconds(500));
            await paths.RefreshAsync(CancellationToken.None);
        }

        Assert.Equal(1, session.WriteAttempts);
        session.SinceDomainChange = TimeSpan.FromSeconds(2);
        await paths.RefreshAsync(CancellationToken.None);
        await paths.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, session.WriteAttempts);
    }

    [Fact]
    public async Task ASessionTheServerDestroyedIsClosedNotReopenedOnThePass()
    {
        // Reopening can wait 30 s for ipfsvc and AppCreate under the command gate, so the pass only
        // drops the dead session and the pair; the next power command opens a session.
        using TemporaryDirectory directory = new();
        var (paths, first) = await WrittenAsync(directory, 30, 37);

        first.Alive = false;
        first.SinceDomainChange = TimeSpan.FromSeconds(3);
        await paths.RefreshAsync(CancellationToken.None);
        await paths.RefreshAsync(CancellationToken.None);

        Assert.True(first.Disposed);
        Assert.Equal(1, first.WriteAttempts);
        Assert.Single(_sessions);
    }

    [Fact]
    public async Task NothingIsSentWithoutARebuildOrOnceTheRequestIsWithdrawn()
    {
        using TemporaryDirectory directory = new();
        var (unchanged, quiet) = await WrittenAsync(directory, 30, 37);
        quiet.SinceDomainChange = TimeSpan.FromMinutes(1);
        await unchanged.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, quiet.WriteAttempts);

        var (released, releasedSession) = await WrittenAsync(directory, 30, 37, "released");
        var beforeRelease = _sessions.Count;
        releasedSession.Rebuild(ago: TimeSpan.FromSeconds(3));
        await released.ReleaseAsync(Firmware, CancellationToken.None);
        await released.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, releasedSession.WriteAttempts);
        Assert.Equal(beforeRelease, _sessions.Count);

        var (switched, switchedSession) = await WrittenAsync(directory, 30, 37, "switched");
        switchedSession.Rebuild(ago: TimeSpan.FromSeconds(3));
        await switched.SelectAsync(IntelPowerPath.Firmware, Firmware, CancellationToken.None);
        await switched.RefreshAsync(CancellationToken.None);
        await switched.SelectAsync(IntelPowerPath.Ipf, Firmware, CancellationToken.None);
        await switched.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, switchedSession.WriteAttempts);
        Assert.Null(_sessions[^1].Written);

        var (closed, closedSession) = await WrittenAsync(directory, 30, 37, "standby");
        var opened = _sessions.Count;
        closed.CloseIpf();
        closedSession.Rebuild(ago: TimeSpan.FromSeconds(3));
        await closed.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, closedSession.WriteAttempts);
        Assert.Equal(opened, _sessions.Count);
    }

    [Fact]
    public async Task AFailedResendClosesTheSessionAndIsNotRepeated()
    {
        using TemporaryDirectory directory = new();
        var (paths, session) = await WrittenAsync(directory, 30, 37);
        session.Rebuild(ago: TimeSpan.FromSeconds(3));
        session.RefuseWrites = true;

        await paths.RefreshAsync(CancellationToken.None);
        await paths.RefreshAsync(CancellationToken.None);

        Assert.Equal(2, session.WriteAttempts);
        Assert.True(session.Disposed);
        Assert.Single(_sessions);
        Assert.Contains(_log, entry => entry.Level == DeviceLogLevel.Warn
                                       && entry.Message.Contains("did not take it again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReadBackBelowTheRequestWarnsOnceAndNeverWritesAgain()
    {
        using TemporaryDirectory directory = new();
        var (paths, session) = await WrittenAsync(directory, 30, 37);
        session.Reported = new CpuPowerLimits(8, 37, 37);

        await paths.RefreshAsync(CancellationToken.None);
        Assert.Equal(0, session.Reads);

        _clock.Advance(IntelPowerPaths.ReadBackDelay);
        await paths.RefreshAsync(CancellationToken.None);
        await paths.RefreshAsync(CancellationToken.None);

        Assert.Equal(1, session.Reads);
        Assert.Equal(1, session.WriteAttempts);
        var warning = Assert.Single(_log, entry => entry.Level == DeviceLogLevel.Warn);
        Assert.Equal("Requested 30/37 W; IPF reports 8/37 W. Something below WSGM's request may govern the CPU: another IPF client or Intel's own policy.", warning.Message);

        // Only the first write of an acquisition is read back; a re-send is read back again.
        paths.WriteIpf(25, 37);
        _clock.Advance(IntelPowerPaths.ReadBackDelay);
        await paths.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, session.Reads);

        session.Reported = new CpuPowerLimits(25, 37, 37);
        session.Rebuild(ago: TimeSpan.FromSeconds(3));
        await paths.RefreshAsync(CancellationToken.None);
        _clock.Advance(IntelPowerPaths.ReadBackDelay);
        await paths.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, session.Reads);
        Assert.Contains(_log, entry => entry.Level == DeviceLogLevel.Info
                                       && entry.Message == "Requested 25/37 W; IPF reports 25/37 W.");
    }

    [Fact]
    public async Task TheClawDirectServiceSendsAPairIpfDroppedAgainOnItsRefresh()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var service = new ClawDirectPowerService(journal, openMsr: null);
        var cycle = new DeviceCycleContext<ClawIdentityState>(Deadline.Never, FakeIdentityReader.CreateState());
        await service.AcquireAsync(cycle, CancellationToken.None);
        var binding = ClawDirectPowerService.Binding(cycle.Identity);
        await service.Paths.SelectAsync(IntelPowerPath.Ipf, binding, CancellationToken.None);
        await service.WriteAsync(30, 37, binding, () => { }, CancellationToken.None);
        var session = Assert.Single(_sessions);

        await service.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, session.WriteAttempts);

        session.Rebuild(ago: TimeSpan.FromSeconds(3));
        await service.RefreshAsync(CancellationToken.None);
        await service.RefreshAsync(CancellationToken.None);

        Assert.Equal(2, session.WriteAttempts);
        Assert.Equal((30, 37), session.Written);
        Assert.Contains(_log, entry => entry.Message == "IPF rebuilt its CPU domain; sent 30/37 W again.");
    }

    [Fact]
    public async Task AProfiledIntelModelSendsAPairIpfDroppedAgainOnItsRefreshAndLeavesTheMsrAlone()
    {
        using TemporaryDirectory directory = new();
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var msr = new RecordingMsr();
        var model = GpdModels.All.Single(model => model.Definition.Id == "gpd-win3");
        var service = new ProfiledPowerService(() => msr, journal, model);
        var cycle = new DeviceCycleContext<ProfiledCycleIdentity>(Deadline.Never, new ProfiledCycleIdentity(Firmware));
        await service.AcquireAsync(cycle, CancellationToken.None);
        var selected = await service.ExecuteAsync(new CapabilityCommand
        {
            CommandId = Guid.NewGuid(),
            CapabilityId = CapabilityIds.PowerBackend,
            RequestedValue = CapabilityValue.Choice(IntelPowerPaths.IpfChoice),
            Deadline = Deadline.Never
        }, Firmware, CancellationToken.None);
        Assert.Equal(CommandOutcome.Applied, selected.Outcome);
        await service.WriteAsync(new CpuPowerLimits(30, 37, 37), Firmware, CancellationToken.None, () => { });
        var session = Assert.Single(_sessions);

        session.Rebuild(ago: TimeSpan.FromSeconds(3));
        await service.RefreshAsync(CancellationToken.None);
        await service.RefreshAsync(CancellationToken.None);

        Assert.Equal(2, session.WriteAttempts);
        Assert.Equal((30, 37), session.Written);
        Assert.Empty(msr.Writes);
        Assert.True(_policy.Running);
    }

    /// <summary>An acquired IPF path whose first write IPF accepted.</summary>
    private async Task<(IntelPowerPaths Paths, FakeSession Session)> WrittenAsync(TemporaryDirectory directory,
        int sustained, int boost, string serviceId = "power")
    {
        var journal = await DeviceRecoveryJournal.OpenAsync(directory.Root, CancellationToken.None);
        var paths = new IntelPowerPaths(journal, serviceId, hasFirmware: true, preferIpf: true);
        paths.Acquire(pawnIo: true);
        await paths.ResumeAsync(Firmware, CancellationToken.None);
        await paths.EnsureIpfAsync(CancellationToken.None);
        await paths.WriteIpfAsync(sustained, boost, CancellationToken.None);
        return (paths, _sessions[^1]);
    }

    /// <summary>MSR 0x610 of a profiled model; the IPF path must never write it.</summary>
    private sealed class RecordingMsr : ICpuPowerTransport
    {
        internal List<CpuPowerLimits> Writes { get; } = [];

        public CpuPowerLimits ReadLimits()
        {
            return new CpuPowerLimits(15, 25, 25);
        }

        public void WriteLimits(CpuPowerLimits limits)
        {
            Writes.Add(limits);
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakePolicy : IIntelPolicyControl
    {
        private int _startType = 2;
        internal bool Running { get; private set; } = true;

        public WindowsServiceState? Read(string name)
        {
            return name == "ipfsvc" ? new WindowsServiceState(_startType, Running) : null;
        }

        public bool IsRunning(string name)
        {
            return name == "ipfsvc" && Running;
        }

        public void DisableAndStop(string name)
        {
            _startType = WindowsServiceControl.Disabled;
            Running = false;
        }

        public void Stop(string name)
        {
            Running = false;
        }

        public void Restore(string name, WindowsServiceState original)
        {
            _startType = original.StartType;
            Running = original.Running;
        }
    }

    private sealed class FakeSession : IIntelIpfSession
    {
        internal (int Sustained, int Boost)? Written { get; private set; }
        internal bool Disposed { get; private set; }
        internal bool RefuseWrites { get; set; }        internal bool Stale { get; set; }

        internal int WriteAttempts { get; private set; }
        internal int Reads { get; private set; }
        internal CpuPowerLimits? Reported { get; set; }

        public bool Alive { get; set; } = true;
        public long DomainGeneration { get; private set; }
        public TimeSpan SinceDomainChange { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>IPF destroyed TCPU and created it again, which dropped the request; the last change was this long ago.</summary>
        internal void Rebuild(TimeSpan ago)
        {
            DomainGeneration++;
            SinceDomainChange = ago;
        }

        public CpuPowerLimits ReadLimits()
        {
            Reads++;
            return Reported
                   ?? new CpuPowerLimits(Written?.Sustained ?? 45, Written?.Boost ?? 65, Written?.Boost ?? 65);
        }

        public void WriteLimits(int sustainedWatts, int boostWatts)
        {
            WriteAttempts++;            if (Stale)
            {
                throw new IntelIpfStaleSessionException("IPF no longer knows this session's handles.");
            }


            if (RefuseWrites)
            {
                throw new IOException("primitive 130/0 failed with ESIF error 0x3EA.");
            }

            Written = (sustainedWatts, boostWatts);
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }
}
