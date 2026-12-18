using LibHandheld.Contracts;
using LibHandheld.Internal.Runtime;
using LibHandheld.Internal.Services;

namespace LibHandheld.Internal.Devices;

internal sealed record ProfiledFeatureContext(string StateDirectory, string Firmware, IDeviceSink Sink)
{
    internal required DeviceRecoveryJournal Journal { get; init; }
    internal HandheldResources Resources { get; init; } = new();
    internal bool ControllerManagementEnabled { get; init; }
    internal DeviceIdentitySnapshot Identity { get; init; } = new();
    internal string DeviceDefinitionId { get; init; } = string.Empty;
}

/// <summary>A family's additional native codec joins the same lifecycle and command serialization.</summary>
internal abstract class ProfiledFeatureService(string serviceId) : DeviceService<ProfiledCycleIdentity>(serviceId)
{
    internal abstract override IReadOnlyList<CapabilityDescriptor> Descriptors { get; }
    internal virtual bool DescriptorsChanged => false;
    internal abstract override IReadOnlyList<CapabilityState> States { get; }

    /// <summary>
    ///     Whether the service is Passive only because its endpoint had not enumerated when it was acquired,
    ///     and it is still waiting for that endpoint.
    /// </summary>
    /// <remarks>
    ///     A cold boot can reach logon before USB enumeration finishes. Such a passive start dispatched
    ///     nothing, so acquiring once the endpoint appears is the first attempt, not a retry of an
    ///     uncertain write.
    /// </remarks>
    internal virtual bool AwaitsLateArrival => false;

    /// <summary>Checks once per observation pass whether the awaited endpoint has appeared.</summary>
    /// <param name="token">Cancels the check.</param>
    /// <returns>True when the engine should release and acquire the service now.</returns>
    /// <remarks>Opens no lasting handle and writes nothing; the waiting budget is owned by the service.</remarks>
    internal virtual ValueTask<bool> LateArrivalAsync(CancellationToken token)
    {
        return ValueTask.FromResult(false);
    }

    internal virtual void AcknowledgeDescriptors()
    {
    }

    /// <summary>Opens or closes the feature's own motion sensors to match the host's demand.</summary>
    /// <param name="wanted">Whether anything reads motion.</param>
    internal virtual void SetMotionDemand(bool wanted)
    {
    }

    internal abstract override ValueTask<CapabilityCommandResult> ExecuteAsync(CapabilityCommand command,
        string firmware,
        CancellationToken token);

    internal override ValueTask RefreshAsync(CancellationToken token)
    {
        return ValueTask.CompletedTask;
    }

    internal virtual ValueTask RefreshAsync(string? capabilityId, CancellationToken token)
    {
        return RefreshAsync(token);
    }

    /// <summary>Reads live measurements without settings observation, recovery or watchdog writes.</summary>
    /// <remarks>
    ///     A maintenance turn runs the full <see cref="RefreshAsync(CancellationToken)" /> instead of this hook,
    ///     so a service that overrides this must also sample those measurements in its full refresh.
    /// </remarks>
    internal virtual ValueTask RefreshTelemetryAsync(CancellationToken token)
    {
        return ValueTask.CompletedTask;
    }

    internal virtual ValueTask SetControllerManagementAsync(bool enabled, CancellationToken token)
    {
        return ValueTask.CompletedTask;
    }
}
