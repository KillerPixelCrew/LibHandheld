using LibHandheld.Families.Acer;
using LibHandheld.Internal.Devices;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Windows;
using LibHandheld.Testing;

namespace LibHandheld.Tests.Acer;

public sealed class AcerControllerModeTests
{
    [Fact]
    public async Task CancelledAcquisitionDoesNotOpenHardware()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var opened = false;
        var service = new AcerControllerModeService(context, () =>
        {
            opened = true;
            return new FixtureMode();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await service.AcquireAsync(Cycle(context), new CancellationToken(canceled: true)));
        Assert.False(opened);
    }

    [Fact]
    public async Task AcquisitionJournalsMacroModeAndReleaseRestoresIt()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode();
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        Assert.True(service.RequiresControllerOwnership);
        await service.AcquireAsync(cycle, CancellationToken.None);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 1), transport.Mode);
        Assert.True(context.Journal.HasUnrestoredMutation(service.ServiceId));
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0),
            context.Journal.OriginalStateFor<AcerControllerMode>(service.ServiceId));

        var release = await service.ReleaseAsync(cycle, CancellationToken.None);
        Assert.Equal(DeviceServiceState.Idle, release.State);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0), transport.Mode);
        Assert.Equal(2, transport.Writes);
        Assert.Empty(context.Journal.OutstandingEntries);
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task AnAlreadyManagedControllerNeedsNoWriteOrRestoration()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode { Mode = new AcerControllerMode(Gamepad: 1, RearKeys: 1) };
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        await service.AcquireAsync(cycle, CancellationToken.None);
        await service.ReleaseAsync(cycle, CancellationToken.None);
        Assert.Equal(0, transport.Writes);
        Assert.Empty(context.Journal.OutstandingEntries);
    }

    [Fact]
    public async Task AnUncertainAcquisitionIsNotRepeatedAndItsOriginalRemainsRecoverable()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode { LoseWriteCompletion = true };
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        await Assert.ThrowsAsync<IOException>(async () => await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(1, transport.Writes);
        Assert.True(context.Journal.HasUnrestoredMutation(service.ServiceId));
        var release = await service.ReleaseAsync(cycle, CancellationToken.None);
        Assert.Equal(DeviceServiceState.Idle, release.State);
        Assert.Equal(2, transport.Writes);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0), transport.Mode);
    }

    [Fact]
    public async Task ARestoreReadbackMismatchIsOnlyLoggedAndTheAcceptedWriteRetiresTheEntryWithoutARetry()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode();
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        await service.AcquireAsync(cycle, CancellationToken.None);
        transport.IgnoreWrites = true;
        var release = await service.ReleaseAsync(cycle, CancellationToken.None);
        Assert.Equal(DeviceServiceState.Idle, release.State);
        Assert.False(context.Journal.HasUnrestoredMutation(service.ServiceId));
        Assert.Equal(2, transport.Writes);
    }

    [Fact]
    public async Task ALaneThatEnumeratesAfterStartIsAcquiredOnceItAppears()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode();
        var present = false;
        var opens = 0;
        var service = new AcerControllerModeService(context, () =>
        {
            opens++;
            return present ? transport : null;
        });
        var cycle = Cycle(context);
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Passive, service.State);
        Assert.True(service.AwaitsLateArrival);

        Assert.False(await service.LateArrivalAsync(CancellationToken.None));
        Assert.Equal(0, transport.Writes);
        Assert.Empty(context.Journal.OutstandingEntries);

        present = true;
        Assert.True(await service.LateArrivalAsync(CancellationToken.None));
        // The probe closed the lane again; nothing was read or written through it.
        Assert.True(transport.Disposed);
        Assert.Equal(0, transport.Writes);

        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Idle, service.State);
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Owned, service.State);
        Assert.False(service.AwaitsLateArrival);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 1), transport.Mode);
        Assert.Equal(1, transport.Writes);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0),
            context.Journal.OriginalStateFor<AcerControllerMode>(service.ServiceId));
        Assert.Equal(4, opens);

        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0), transport.Mode);
        Assert.Empty(context.Journal.OutstandingEntries);
    }

    [Fact]
    public async Task TheWaitForALateLaneIsBoundedAndNotRestartedByALaneThatVanishesAgain()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode();
        var present = false;
        var service = new AcerControllerModeService(context, () => present ? transport : null);
        var cycle = Cycle(context);
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        for (var check = 1; check < AcerControllerModeService.LateLaneChecks; check++)
        {
            Assert.False(await service.LateArrivalAsync(CancellationToken.None));
        }

        // The lane shows up on the last check but is gone again when acquisition opens it.
        present = true;
        Assert.True(await service.LateArrivalAsync(CancellationToken.None));
        present = false;
        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Passive, service.State);
        Assert.False(service.AwaitsLateArrival);
        present = true;
        Assert.False(await service.LateArrivalAsync(CancellationToken.None));
        Assert.Equal(0, transport.Writes);

        // A new acquisition by the host, such as a start or resume, waits again.
        present = false;
        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.True(service.AwaitsLateArrival);
    }

    [Fact]
    public async Task TheEngineAcquiresTheManagedModeWhenTheLaneEnumeratesAfterStart()
    {
        using var directory = new TemporaryDirectory();
        var transport = new FixtureMode();
        var present = false;
        var profile = AcerModels.Atlas8 with
        {
            Controller = null, Motion = null, Touchpad = null, CreateOemSource = null, KeyboardChords = [],
            ServiceFactories = [context => new AcerControllerModeService(context, () => Volatile.Read(ref present)
                ? transport
                : null)]
        };
        await using var engine = new ProfiledDeviceEngine(profile);
        var host = new TestPluginHostAdapter(1);
        var started = await engine.StartAsync(new EngineStartContext
        {
            Host = host, Identity = new DeviceIdentitySnapshot { BiosVersion = "V1.04" },
            DeviceDefinitionId = profile.Definition.Id, StateDirectory = directory.Root,
            Journal = TestRecovery.Open(directory.Root), ControllerManagementEnabled = true
        }, CancellationToken.None);
        Assert.Equal(EngineOperationalState.Passive, started.State);
        Assert.Equal(0, transport.Writes);

        Volatile.Write(ref present, true);
        engine.RequestObservation();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (transport.Mode != new AcerControllerMode(Gamepad: 1, RearKeys: 1))
        {
            await Task.Delay(20, deadline.Token);
        }

        Assert.Equal(1, transport.Writes);
        await engine.StopAsync(new EngineStopContext(Deadline.Never), CancellationToken.None);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0), transport.Mode);
        Assert.Equal(2, transport.Writes);
    }

    [Fact]
    public async Task ALaneThatDoesNotAnswerAtStartIsAskedAgainAndWrittenOnlyOnce()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode { UnansweredReads = 2 };
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Passive, service.State);
        Assert.True(service.AwaitsLateArrival);
        Assert.True(transport.Disposed);
        Assert.Equal(0, transport.Writes);
        Assert.Empty(context.Journal.OutstandingEntries);

        // Still booting on the next observation: the remaining wait is kept, not restarted.
        Assert.True(await service.LateArrivalAsync(CancellationToken.None));
        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Passive, service.State);
        Assert.True(service.AwaitsLateArrival);
        Assert.Equal(0, transport.Writes);

        Assert.True(await service.LateArrivalAsync(CancellationToken.None));
        service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        Assert.Equal(DeviceServiceState.Owned, service.State);
        Assert.False(service.AwaitsLateArrival);
        Assert.Equal(1, transport.Writes);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 1), transport.Mode);
        Assert.Equal(new AcerControllerMode(Gamepad: 1, RearKeys: 0),
            context.Journal.OriginalStateFor<AcerControllerMode>(service.ServiceId));
    }

    [Fact]
    public async Task AnUnansweredLaneIsAskedAtMostForTheBoundedWait()
    {
        using var directory = new TemporaryDirectory();
        var context = Context(directory.Root);
        var transport = new FixtureMode { UnansweredReads = int.MaxValue };
        var service = new AcerControllerModeService(context, () => transport);
        var cycle = Cycle(context);
        service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
        var attempts = 1;
        while (service.AwaitsLateArrival)
        {
            Assert.True(await service.LateArrivalAsync(CancellationToken.None));
            service.ApplyResult(await service.ReleaseAsync(cycle, CancellationToken.None));
            service.ApplyResult(await service.AcquireAsync(cycle, CancellationToken.None));
            attempts++;
        }

        Assert.Equal(AcerControllerModeService.LateLaneChecks + 1, attempts);
        Assert.Equal(DeviceServiceState.Passive, service.State);
        Assert.Equal(0, transport.Writes);
    }

    [Fact]
    public async Task ADInputSourceDisconnectsWhenItsCollectionLeavesBeforeAReaderAttached()
    {
        var dinput = new HidCollection
        {
            DevicePath = @"\\?\hid#vid_0502&pid_f90a", InstancePath = @"HID\VID_0502&PID_F90A\1",
            VendorId = 0x0502, ProductId = 0xF90A, ReleaseNumber = 0x0105, UsagePage = 1, Usage = 5,
            InputLength = 64, OutputLength = 32, FeatureLength = 0, PhysicalLocation = "PCIROOT(0)#USB(1)"
        };
        HidCollection? present = dinput;
        var edges = new List<(string Id, bool Down)>();
        await using var source = new AcerButtonSource(() => present);
        Assert.True(await source.StartAsync((id, _, down) => edges.Add((id, down)), CancellationToken.None));
        Assert.True(source.IsConnected);
        source.OnUsages([13]);
        Assert.Equal(new[] { ("guide", true) }, edges);

        // The mode service switched the pad to XInput and no controller reader ever opened the
        // DInput collection, so nothing reports its loss; the engine must still reconnect the source.
        present = null;
        Assert.False(source.IsConnected);
    }

    [Fact]
    public void ModePacketsDoNotContainProfileOrOtherFeatureWrites()
    {
        Assert.Equal("0F00003C26", Convert.ToHexString(AcerControllerTransport.ModePacket().AsSpan(0, 5)));
        var packet = AcerControllerTransport.ModePacket(new AcerControllerMode(Gamepad: 1, RearKeys: 1));
        Assert.Equal(64, packet.Length);
        Assert.Equal("0F00003C240101", Convert.ToHexString(packet.AsSpan(0, 7)));
        Assert.All(packet.Skip(7), item => Assert.Equal(0, item));
        Assert.Throws<ArgumentOutOfRangeException>(() => AcerControllerTransport.ModePacket(
            new AcerControllerMode(Gamepad: 7, RearKeys: 0)));
    }

    [Fact]
    public void MeasuredRearCombinationEdgesStayHeldAcrossUnrelatedReports()
    {
        var edges = new List<(string Id, bool Down)>();
        using var state = new AcerButtonState((id, _, down) => edges.Add((id, down)));
        foreach (var hex in new[]
                 {
                     "9A0200000000000000000000000000", "9A0600000000000000000000000000",
                     "9B00000080FF7F0080FF7F00000000", "9A0200000000000000000000000000",
                     "9A0000000000000000000000000000"
                 })
        {
            state.HandleVendorReport(Convert.FromHexString(hex));
        }

        Assert.Equal(new[] { ("m1", true), ("m2", true), ("m2", false), ("m1", false) }, edges);
    }

    private static ProfiledFeatureContext Context(string root)
    {
        return new ProfiledFeatureContext(root, "atlas|V1.03", new TestPluginHostAdapter(1))
        {
            Journal = TestRecovery.Open(root)
        };
    }

    private static DeviceCycleContext<ProfiledCycleIdentity> Cycle(ProfiledFeatureContext context)
    {
        return new DeviceCycleContext<ProfiledCycleIdentity>(Deadline.Never, new ProfiledCycleIdentity(context.Firmware));
    }

    private sealed class FixtureMode : IAcerControllerModeTransport
    {
        public AcerControllerMode Mode { get; set; } = new(Gamepad: 1, RearKeys: 0);
        public int Writes { get; private set; }
        public bool Disposed { get; private set; }
        public bool LoseWriteCompletion { get; set; }
        public bool IgnoreWrites { get; set; }
        public int UnansweredReads { get; set; }

        public ValueTask<AcerControllerMode> ReadModeAsync(CancellationToken token)
        {
            if (UnansweredReads > 0)
            {
                UnansweredReads--;
                return ValueTask.FromException<AcerControllerMode>(
                    new TimeoutException("No matching HID reply arrived within 1000 ms."));
            }

            return ValueTask.FromResult(Mode);
        }

        public ValueTask WriteModeAsync(AcerControllerMode mode, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Writes++;
            if (!IgnoreWrites)
            {
                Mode = mode;
            }

            if (LoseWriteCompletion)
            {
                LoseWriteCompletion = false;
                throw new IOException("Lost completion after dispatch.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
