using System.Collections.Concurrent;
using LibHandheld.Contracts;
using LibHandheld.Families.Generic;
using LibHandheld.Internal.Capabilities;
using LibHandheld.Internal.Lifecycle;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Services;
using LibHandheld.Internal.Transports;
using LibHandheld.Internal.Windows;

namespace LibHandheld.Internal.Devices;

/// <summary>A model profile selects codecs; this engine owns the common lifecycle and semantic operations.</summary>
internal sealed partial class ProfiledDeviceEngine : NativeEngine
{
    private readonly ConcurrentDictionary<string, bool> _accessoryChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HidCollection> _accessoryCollections = new(StringComparer.OrdinalIgnoreCase);
    private readonly DeviceCommandSerializer _commands;
    private readonly Lock _inputGate = new();
    private readonly List<ProfiledFeatureService> _nativeServices = [];
    private readonly Dictionary<string, CanonicalButtons> _oemHeld = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _oemPressIds = new(StringComparer.Ordinal);
    private readonly Func<EcFanProfile, IEmbeddedController> _openEc;
    private readonly Func<ICpuPowerTransport>? _openPower;
    private readonly ProfiledDeviceModel _profile;
    private readonly List<DeviceService<ProfiledCycleIdentity>> _services = [];
    private HidInterfaceNotifications? _accessoryNotifications;
    private CanonicalButtons _buttons;
    private ProfiledControllerService? _controller;
    private ProfiledOemService? _oem;
    private ProfiledCycleIdentity _cycleIdentity = new("unknown");
    private ProfiledFanService? _fan;
    private ProfiledFeatureContext? _featureContext;
    private DeviceIdentitySnapshot? _identity;
    private DeviceRecoveryJournal? _journal;
    private bool _manageController;
    private StandardMotionSource? _motion;
    private Task _oemPublication = Task.CompletedTask;
    private long _oemSequence;
    private ProfiledPowerService? _power;
    private readonly HashSet<DeviceService<ProfiledCycleIdentity>> _sleepingPower = [];
    private volatile bool _motionWanted = true;
    private volatile bool _quiescing = true;
    private IDeviceSink? _sink;
    private CapabilityDescriptorSet? _surface;
    private StandardControllerTouchpad? _touchpad;

    internal ProfiledDeviceEngine(ProfiledDeviceModel profile)
        : this(profile, null,
            fan => PawnIoEmbeddedController.OpenIndexed(fan.IndexPort, fan.DataPort))
    {
    }

    internal ProfiledDeviceEngine(ProfiledDeviceModel profile, Func<ICpuPowerTransport>? openPower,
        Func<EcFanProfile, IEmbeddedController> openEc)
    {
        _profile = profile;
        _openPower = openPower;
        _openEc = openEc;
        _commands = new DeviceCommandSerializer(profile.Definition.Name, () => _quiescing ? null : _surface,
            RefreshAsync, PublishAsync, RefreshTelemetryAsync);
    }


    public ValueTask<EngineStartResult> StartAsync(EngineStartContext context, CancellationToken token)
    {
        return _commands.RunAsync(async () =>
        {
            _identity = context.Identity;
            if (context.DeviceDefinitionId != _profile.Definition.Id)
            {
                throw new InvalidOperationException(
                    "An exact device identity must be selected before native acquisition.");
            }

            _sink = context.Host;
            _services.Clear();
            _sleepingPower.Clear();

            _manageController = context.ControllerManagementEnabled;
            lock (_inputGate)
            {
                _buttons = CanonicalButtons.None;
                _oemHeld.Clear();
            }

            _cycleIdentity = new ProfiledCycleIdentity(string.Join("|", _profile.Definition.Id,
                _identity.BiosVersion ?? "unknown-bios", _identity.EcFirmwareVersion ?? "unknown-ec"));
            _journal = context.Journal;
            await _journal.BeginCycleAsync(token).ConfigureAwait(false);
            var featureContext =
                new ProfiledFeatureContext(context.StateDirectory, _cycleIdentity.Firmware, context.Host)
                {
                    Journal = context.Journal, Resources = context.Resources,
                    ControllerManagementEnabled = _manageController, Identity = context.Identity,
                    DeviceDefinitionId = context.DeviceDefinitionId
                };
            _featureContext = featureContext;
            try
            {
                _accessoryNotifications = new HidInterfaceNotifications(AsusAuraProtocol.Vendor,
                    AsusAuraTransport.Products, (path, arrived) =>
                    {
                        _accessoryChanges[path] = arrived;
                        _commands.RequestObservation();
                    });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DeviceTrace.Warn("asus-accessories", exception.Message);
            }

            if (_profile.UseStandardServices)
            {
                _power = new ProfiledPowerService(() => OpenPower(featureContext), _journal, _profile);
                _services.Add(_power);
                if (_profile.Fan is { } fan)
                {
                    _fan = new ProfiledFanService(fan, () => _openEc(fan), _journal);
                    _services.Add(_fan);
                }
            }

            _nativeServices.Clear();
            if (_profile.UseProcessorSettings
                && (_profile.UseStandardServices || !string.IsNullOrWhiteSpace(context.Identity.ProcessorName)))
            {
                var processorClocks = ProcessorClockLimits.For(context.DeviceDefinitionId, context.Identity.ProcessorName);
                var processor = new ProfiledProcessorService(featureContext, _profile.Cpu,
                    processorClocks.Minimum, processorClocks.Maximum);
                _nativeServices.Add(processor);
                _services.Add(processor);
            }

            foreach (var factory in _profile.ServiceFactories)
            {
                var service = factory(featureContext);
                service.SetMotionDemand(_motionWanted);
                _nativeServices.Add(service);
                _services.Add(service);
            }

            _accessoryCollections.Clear();
            var accessoryIdentity = GenericAsusService.MatchesAccessoryIdentity(context.Identity);
            if (accessoryIdentity)
            {
                foreach (var collection in AsusAuraTransport.DiscoverCollections())
                {
                    _accessoryCollections[collection.DevicePath] = collection;
                }
            }

            UpdateAccessoryService(featureContext, accessoryIdentity);

            if (_profile.Motion is { } motion)
            {
                _motion = new StandardMotionSource(motion);
                _motion.SetWanted(_motionWanted);
                _services.Add(new ProfiledMotionService(_motion));
            }

            if (_profile.Touchpad is { } touch)
            {
                _touchpad = new StandardControllerTouchpad(touch);
                _services.Add(new ProfiledTouchService(_touchpad));
            }

            if (_profile.KeyboardChords.Count != 0 || _profile.CreateOemSource is not null)
            {
                _oem = new ProfiledOemService(_profile, OnOem, () => _manageController);
                _services.Add(_oem);
            }

            if (_profile.Controller is { } controller)
            {
                _controller = new ProfiledControllerService(new StandardControllerSource(controller), context.Host,
                    () =>
                    {
                        lock (_inputGate)
                        {
                            return _buttons;
                        }
                    }, () => _motion?.Latest, () => _touchpad?.Latest ?? default, () => _oem?.HidButtons,
                    () => _oem?.PadSubstitute);
                _services.Add(_controller);
            }

            try
            {
                await DeviceServiceLifecycle.AcquireAllAsync(WantedServices(), Context(Deadline.Never), token)
                    .ConfigureAwait(false);
                _quiescing = false;
                BuildSurface();
                await context.Host.PublishDescriptorsAsync(_surface!, token).ConfigureAwait(false);
                await PublishOemDescriptorsAsync(token).ConfigureAwait(false);
                await PublishAsync(token).ConfigureAwait(false);
                _commands.StartObservation();
                return Result();
            }
            catch
            {
                _quiescing = true;
                await DeviceServiceLifecycle
                    .RollBackStartAsync(_services, Context(Deadline.After(TimeSpan.FromSeconds(5))), _sink, _surface)
                    .ConfigureAwait(false);
                throw;
            }
        }, token);
    }

    public ValueTask<CapabilityCommandResult> ExecuteCommandAsync(CapabilityCommand command, CancellationToken token)
    {
        return _commands.ExecuteAsync(command, async cancellation =>
        {
            if (_surface is null
                || !_controlOwners.TryGetValue((command.CapabilityId, command.InstanceId), out var owner)
                || (!owner.Descriptor.SupportsWrite && !owner.Descriptor.SupportsAction))
            {
                return CommandResults.Rejected(command, CapabilityReasonCode.Unsupported,
                    "This model has no writable capability with that identity.");
            }

            if (cancellation.IsCancellationRequested)
            {
                return CommandResults.Rejected(command, CapabilityReasonCode.Quiescing,
                    "The device command was cancelled before dispatch.", true);
            }

            if (_sleepingPower.Contains(owner.Service))
            {
                return CommandResults.Rejected(command, CapabilityReasonCode.Quiescing,
                    "The service is suspended during display sleep.");
            }

            if (CommandAdmission.Validate(command, owner.Descriptor, _surface.Descriptors) is { } invalid)
            {
                return CommandResults.Rejected(command, invalid);
            }

            return await owner.Service.ExecuteAsync(command, _cycleIdentity.Firmware, cancellation)
                .ConfigureAwait(false);
        }, token);
    }

    public ValueTask SuspendAsync(EngineQuiesceContext context, CancellationToken token)
    {
        _quiescing = true;
        _commands.StopObservation();
        return _commands.RunAsync(async () =>
        {
            await DeviceServiceLifecycle.SuspendAllAsync(_services.Where(service => !_sleepingPower.Contains(service)).ToArray(), Context(context.Deadline), token)
                .ConfigureAwait(false);
            lock (_inputGate)
            {
                _buttons = CanonicalButtons.None;
                _oemHeld.Clear();
            }
        }, token);
    }

    public ValueTask<EngineStartResult> ResumeAsync(EngineResumeContext context, CancellationToken token)
    {
        return _commands.RunAsync(async () =>
        {
            await _journal!.BeginCycleAsync(token).ConfigureAwait(false);
            await DeviceServiceLifecycle.AcquireAllAsync(WantedServices(), Context(context.Deadline), token)
                .ConfigureAwait(false);
            _sleepingPower.Clear();
            _quiescing = false;
            BuildSurface();
            await _sink!.PublishDescriptorsAsync(_surface!, token).ConfigureAwait(false);
            await PublishOemDescriptorsAsync(token).ConfigureAwait(false);
            await PublishAsync(token).ConfigureAwait(false);
            _commands.StartObservation();
            return Result();
        }, token);
    }

    public ValueTask<bool> SetPowerControlSuspendedAsync(bool suspended, Deadline deadline, CancellationToken token)
    {
        return _commands.RunAsync(async () =>
        {
            if (_quiescing)
            {
                return false;
            }

            var services = WantedServices().Where(service => service.SupportsDisplayPowerHandoff || IsDisplaySleepReader(service)).ToArray();
            if (services.Length == 0)
            {
                return false;
            }

            if (suspended)
            {
                _commands.StopObservation();
            }
            else if (_sleepingPower.Count > 0)
            {
                // The observer shares this command lane, so its first read follows the wake handoff.
                _commands.StartObservation();
            }

            // Return power to firmware even if closing a controller reader subsequently times out.
            foreach (var service in suspended ? services.Reverse().OrderBy(IsDisplaySleepReader) : services.AsEnumerable())
            {
                if (suspended)
                {
                    // Record before dispatch: overlapping notifications must not retry an uncertain handoff.
                    if (!_sleepingPower.Add(service))
                    {
                        continue;
                    }

                    await DeviceServiceLifecycle.SuspendAsync(service, Context(deadline), token).ConfigureAwait(false);
                }
                else if (_sleepingPower.Contains(service))
                {
                    if (service.State != DeviceServiceState.Owned)
                    {
                        await DeviceServiceLifecycle.AcquireAsync(service, Context(deadline), token).ConfigureAwait(false);
                    }

                    _sleepingPower.Remove(service);
                }

                await PublishAsync(token).ConfigureAwait(false);
                if (service.State is DeviceServiceState.Faulted or DeviceServiceState.ReleasedUnverified)
                {
                    throw new IOException(service.Reason?.Detail ?? "Power ownership transition could not be verified.");
                }
            }

            return true;
        }, token);
    }

    public ValueTask ReleaseControllerAsync(EngineControllerReleaseContext context, CancellationToken token)
    {
        return SetControllerManagementAsync(new EngineControllerManagementContext(false, context.Deadline), token);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Runs on the caller's thread outside the command lane: opening or closing a sensor pair writes
    ///     no hardware state, and the sources serialize their own sessions.
    /// </remarks>
    public void SetMotionDemand(bool wanted)
    {
        _motionWanted = wanted;
        _motion?.SetWanted(wanted);
        // The start lane may be filling the list; a feature it adds afterwards reads _motionWanted itself.
        // Indexing never throws the enumerator's concurrent-modification error.
        for (var i = 0; i < _nativeServices.Count; i++)
        {
            ProfiledFeatureService? feature;
            try
            {
                feature = _nativeServices[i];
            }
            catch (ArgumentOutOfRangeException)
            {
                break;
            }

            feature?.SetMotionDemand(wanted);
        }
    }

    public ValueTask SetControllerManagementAsync(EngineControllerManagementContext context, CancellationToken token)
    {
        return _commands.RunAsync(async () =>
        {
            if (_manageController == context.Enabled)
            {
                if (context.Enabled)
                {
                    foreach (var native in _nativeServices)
                    {
                        await native.SetControllerManagementAsync(true, token).ConfigureAwait(false);
                    }

                    foreach (var service in WantedServices().Where(service =>
                                 service.RequiresControllerOwnership && !_sleepingPower.Contains(service) && service.State != DeviceServiceState.Owned))
                    {
                        await DeviceServiceLifecycle.ReleaseAsync(service, Context(context.Deadline), token)
                            .ConfigureAwait(false);
                        if (service.State != DeviceServiceState.Idle)
                        {
                            throw new InvalidOperationException(
                                "Physical input ownership has not been released; a second reader cannot be acquired.");
                        }

                        await DeviceServiceLifecycle.AcquireAsync(service, Context(context.Deadline), token)
                            .ConfigureAwait(false);
                    }

                    await PublishAsync(token).ConfigureAwait(false);
                }

                return;
            }

            foreach (var service in _services.Where(IsInputReader).Reverse())
            {
                await DeviceServiceLifecycle.ReleaseAsync(service, Context(context.Deadline), token)
                    .ConfigureAwait(false);
            }

            if (_services.Any(service => IsInputReader(service) && service.State != DeviceServiceState.Idle))
            {
                throw new InvalidOperationException(
                    "Physical input ownership has not been released; a second reader cannot be acquired.");
            }

            var displaySleeping = _sleepingPower.Count > 0;
            _sleepingPower.RemoveWhere(IsDisplaySleepReader);
            _manageController = context.Enabled;
            lock (_inputGate)
            {
                _buttons = CanonicalButtons.None;
                _oemHeld.Clear();
            }

            foreach (var native in _nativeServices)
            {
                await native.SetControllerManagementAsync(context.Enabled, token).ConfigureAwait(false);
            }

            foreach (var service in WantedServices().Where(IsInputReader))
            {
                if (displaySleeping && IsDisplaySleepReader(service))
                {
                    _sleepingPower.Add(service);
                    continue;
                }

                await DeviceServiceLifecycle.AcquireAsync(service, Context(context.Deadline), token)
                    .ConfigureAwait(false);
            }

            await PublishOemDescriptorsAsync(token).ConfigureAwait(false);
            await PublishAsync(token).ConfigureAwait(false);
        }, token);
    }

    public async ValueTask ApplyHapticOutputAsync(HapticOutputFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_quiescing && _manageController)
        {
            foreach (var service in _services)
            {
                await service.ApplyHapticOutputAsync(frame, token).ConfigureAwait(false);
            }
        }
    }

    public ValueTask<IReadOnlyDictionary<string, string>> GetDiagnosticsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(_services.ToDictionary(
            service => service.ServiceId, service => service.State.ToString(), StringComparer.Ordinal));
    }

    public ValueTask<EngineStopResult> StopAsync(EngineStopContext context, CancellationToken token)
    {
        _quiescing = true;
        _commands.StopObservation();
        return _commands.RunAsync(async () =>
        {
            await DeviceServiceLifecycle.ReleaseAllAsync(_services, Context(context.Deadline), token)
                .ConfigureAwait(false);
            lock (_inputGate)
            {
                _buttons = CanonicalButtons.None;
                _oemHeld.Clear();
            }

            var failed = _services.Any(service => service.State == DeviceServiceState.Faulted);
            var unverified = _services.Any(service => service.State == DeviceServiceState.ReleasedUnverified);
            unverified |= _journal?.OutstandingEntries.Count > 0;
            if (_sink is not null)
            {
                await _sink.PublishOemControlsAsync([], CancellationToken.None).ConfigureAwait(false);
            }

            _surface = null;
            return new EngineStopResult
            {
                Status = failed ? EngineStopStatus.Failed :
                    unverified ? EngineStopStatus.Unverified : EngineStopStatus.Clean
            };
        }, token);
    }

    public async ValueTask DisposeAsync()
    {
        _quiescing = true;
        _accessoryNotifications?.Dispose();
        _accessoryNotifications = null;
        _commands.StopObservation();
        await _commands.RunAsync(async () =>
        {
            foreach (var service in _services.AsEnumerable().Reverse())
            {
                await service.DisposeAsync().ConfigureAwait(false);
            }

            await _oemPublication.ConfigureAwait(false);
            _services.Clear();
        }, CancellationToken.None).ConfigureAwait(false);
        _commands.Dispose();
    }

    private ICpuPowerTransport OpenPower(ProfiledFeatureContext context)
    {
        if (_openPower is not null)
        {
            return _openPower();
        }

        if (_profile.OpenPower is not null)
        {
            return _profile.OpenPower(context);
        }

        if (_profile.Cpu == CpuPowerKind.Amd)
        {
            return AmdSmuTransport.Open();
        }

        return IntelMsrPowerTransport.Open();
    }

    private DeviceCycleContext<ProfiledCycleIdentity> Context(Deadline deadline)
    {
        return new DeviceCycleContext<ProfiledCycleIdentity>(deadline, _cycleIdentity);
    }

    private IEnumerable<DeviceService<ProfiledCycleIdentity>> WantedServices()
    {
        return _services.Where(IsWanted);
    }

    // The services that read physical input, released and reacquired together when controller management changes.
    private static bool IsInputReader(DeviceService<ProfiledCycleIdentity> service)
    {
        return service.RequiresControllerOwnership || service is ProfiledOemService;
    }

    private bool IsDisplaySleepReader(DeviceService<ProfiledCycleIdentity> service)
    {
        return _profile.SuspendGamepadReadersOnDisplaySleep && service is ProfiledControllerService or ProfiledOemService;
    }

    private bool IsWanted(DeviceServiceStatus service)
    {
        return _manageController || service is not DeviceService<ProfiledCycleIdentity>
        {
            RequiresControllerOwnership: true
        };
    }

    private EngineStartResult Result()
    {
        return DeviceServiceLifecycle.StartResult(_services,
            IsWanted, "No model service could be acquired.", _sink);
    }

    private void OnOem(string id, CanonicalButtons button, bool down)
    {
        string pressId;
        lock (_inputGate)
        {
            if (down)
            {
                _oemHeld[id] = button;
            }
            else
            {
                _oemHeld.Remove(id);
            }

            _buttons = CanonicalButtons.None;
            foreach (var held in _oemHeld.Values)
            {
                _buttons |= held;
            }

            if (down || !_oemPressIds.TryGetValue(id, out pressId!))
            {
                pressId = $"{id}:{++_oemSequence}";
                _oemPressIds[id] = pressId;
            }
        }

        if (_sink is { } sink && (!_quiescing || !down))
        {
            var input = new OemControlEvent(id, OemPressKind.Short, DateTimeOffset.UtcNow,
                pressId, down ? OemControlEdge.Pressed : OemControlEdge.Released);
            lock (_inputGate)
            {
                if (!_oemPublication.IsCompletedSuccessfully)
                {
                    _oemPublication = PublishOemAfterAsync(_oemPublication, sink, input);
                    return;
                }

                var publication = sink.PublishOemEventAsync(input, CancellationToken.None);
                if (publication.IsCompletedSuccessfully)
                {
                    publication.GetAwaiter().GetResult();
                }
                else
                {
                    _oemPublication = FinishOemPublicationAsync(publication);
                }
            }
        }
    }

    private static async Task PublishOemAfterAsync(Task previous, IDeviceSink sink, OemControlEvent input)
    {
        await previous.ConfigureAwait(false);
        await FinishOemPublicationAsync(sink.PublishOemEventAsync(input, CancellationToken.None)).ConfigureAwait(false);
    }

    private static async Task FinishOemPublicationAsync(ValueTask publication)
    {
        try
        {
            await publication.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DeviceTrace.Change("oem", "publication", exception.Message, DeviceTraceLevel.Warn);
        }
    }

    private async ValueTask RefreshTelemetryAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_fan is { State: DeviceServiceState.Owned })
        {
            // Only explicitly declared sensors are sampled; accepted control intent is retained.
            await _fan.RefreshAsync(token).ConfigureAwait(false);
        }

        foreach (var service in _nativeServices)
        {
            if (service.State is DeviceServiceState.Owned or DeviceServiceState.Degraded)
            {
                await service.RefreshTelemetryAsync(token).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask RefreshAsync(string? id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await ObserveAccessoriesAsync(token).ConfigureAwait(false);
        // One capability refreshes the services that own its instances on the published surface, each once.
        var targets = id is null
            ? _services.ToArray()
            : _controlOwners.Where(pair => pair.Key.Id == id).Select(pair => pair.Value.Service).Distinct().ToArray();
        foreach (var service in targets)
        {
            if (_sleepingPower.Contains(service))
            {
                continue;
            }

            if (service is ProfiledFeatureService feature)
            {
                await feature.RefreshAsync(id, token).ConfigureAwait(false);
            }
            else
            {
                await service.RefreshAsync(token).ConfigureAwait(false);
            }
        }

        if (_nativeServices.Any(service => service.DescriptorsChanged))
        {
            BuildSurface();
            await _sink!.PublishDescriptorsAsync(_surface!, token).ConfigureAwait(false);
        }

        if (id is null)
        {
            // Before the input readers reconnect: a mode owner such as Acer's selects the reporting the
            // readers depend on.
            await AcquireLateArrivalsAsync(token).ConfigureAwait(false);
        }

        foreach (var service in WantedServices().Where(service =>
                     service is ProfiledTouchService { NeedsReconnect: true }
                         or ProfiledOemService { NeedsReconnect: true }).ToArray())
        {
            await DeviceServiceLifecycle.ReleaseAsync(service, Context(Deadline.After(TimeSpan.FromSeconds(2))), token)
                .ConfigureAwait(false);
            if (service.State == DeviceServiceState.Idle)
            {
                await DeviceServiceLifecycle
                    .AcquireAsync(service, Context(Deadline.After(TimeSpan.FromSeconds(2))), token)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Acquires a service that started passive because its endpoint had not enumerated, once it has.</summary>
    /// <remarks>
    ///     The passive start dispatched nothing, so this acquisition is the first, journaled as usual. Each
    ///     service bounds its own wait; a service the host does not want or that sleeps with the display
    ///     is left alone.
    /// </remarks>
    private async ValueTask AcquireLateArrivalsAsync(CancellationToken token)
    {
        foreach (var service in _nativeServices)
        {
            if (!service.AwaitsLateArrival || !IsWanted(service) || _sleepingPower.Contains(service)
                || !await service.LateArrivalAsync(token).ConfigureAwait(false))
            {
                continue;
            }

            await DeviceServiceLifecycle.ReleaseAsync(service, Context(Deadline.After(TimeSpan.FromSeconds(2))), token)
                .ConfigureAwait(false);
            if (service.State == DeviceServiceState.Idle)
            {
                await DeviceServiceLifecycle
                    .AcquireAsync(service, Context(Deadline.After(TimeSpan.FromSeconds(2))), token)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Asks the observation loop for a full pass now instead of at its next interval.</summary>
    internal void RequestObservation()
    {
        _commands.RequestObservation();
    }

    private async ValueTask ObserveAccessoriesAsync(CancellationToken token)
    {
        if (_accessoryChanges.IsEmpty || _featureContext is null)
        {
            return;
        }

        foreach (var change in _accessoryChanges)
        {
            if (!_accessoryChanges.TryRemove(change.Key, out var arrived))
            {
                continue;
            }

            if (!arrived)
            {
                _accessoryCollections.Remove(change.Key);
                continue;
            }

            var collection = HidDevices.DescribePath(change.Key);
            if (collection is not null && collection.VendorId == AsusAuraProtocol.Vendor
                                       && AsusAuraTransport.Products.Contains(collection.ProductId)
                                       && !string.IsNullOrWhiteSpace(collection.PhysicalLocation))
            {
                _accessoryCollections[change.Key] = collection;
            }
        }

        if (UpdateAccessoryService(_featureContext, _accessoryCollections.Count > 0) is { } created)
        {
            await DeviceServiceLifecycle.AcquireAsync(created, Context(Deadline.After(TimeSpan.FromSeconds(2))), token)
                .ConfigureAwait(false);
            BuildSurface();
            await _sink!.PublishDescriptorsAsync(_surface!, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Hands the current accessory collections to the model's one ASUS service, first adding an
    ///     accessory-only service when the model has none and <paramref name="create" /> asks for it.
    /// </summary>
    /// <returns>The accessory-only service this call added, which the caller acquires; otherwise null.</returns>
    private GenericAsusService? UpdateAccessoryService(ProfiledFeatureContext featureContext, bool create)
    {
        var asus = _nativeServices.OfType<GenericAsusService>().SingleOrDefault();
        GenericAsusService? created = null;
        if (asus is null && create)
        {
            asus = created = new GenericAsusService(featureContext, firmwareControls: false);
            _nativeServices.Add(created);
            _services.Add(created);
        }

        asus?.SetAccessoryCollections(_accessoryCollections.Values.ToArray());
        return created;
    }

    private ValueTask PublishOemDescriptorsAsync(CancellationToken token)
    {
        return _sink!.PublishOemControlsAsync(
            Array.AsReadOnly(_profile.OemControls
                .Where(control => _manageController || !control.RequiresControllerAcquisition)
                .Concat(_nativeServices.SelectMany(service => service.OemControls))
                .Concat(_profile.KeyboardChords.Where(chord => _manageController || !chord.RequiresController)
                    .GroupBy(chord => chord.Id, StringComparer.Ordinal).Select(group => group.First()).Select(chord =>
                        CapabilityDescriptors.OemControl(chord.Id, chord.Label,
                            chord.Button is CanonicalButtons.RearPaddle1 or CanonicalButtons.RearPaddle2
                                or CanonicalButtons.RearPaddle3 or CanonicalButtons.RearPaddle4
                                ? OemControlPlacement.Rear
                                : OemControlPlacement.Front,
                            chord.RequiresController,
                            chord.Button & (CanonicalButtons.Guide | CanonicalButtons.QuickAccess)))).GroupBy(control => control.ControlId, StringComparer.Ordinal).Select(group =>
                {
                    var control = group.First();
                    return control.ControllerButton != CanonicalButtons.None
                        ? control
                        : control with
                        {
                            ControllerButton = group.Select(item => item.ControllerButton)
                                .FirstOrDefault(button => button != CanonicalButtons.None)
                        };
                })
                .ToArray()), token);
    }
}
