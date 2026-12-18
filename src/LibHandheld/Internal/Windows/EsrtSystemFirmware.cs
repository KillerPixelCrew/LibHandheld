namespace LibHandheld.Internal.Windows;

/// <summary>The system firmware resource Windows reads from the UEFI ESRT.</summary>
/// <param name="ResourceId">The ESRT resource GUID, which Windows Update uses as <c>UEFI\RES_{guid}</c>.</param>
/// <param name="Version">The 32-bit firmware version the firmware reports.</param>
/// <param name="LastAttemptVersion">The version of the last capsule Windows tried, or 0 when none was.</param>
/// <param name="LastAttemptStatus">That attempt's status; 0 is success or no attempt.</param>
internal sealed record EsrtSystemFirmware(Guid ResourceId, uint Version, uint LastAttemptVersion, uint LastAttemptStatus);
