using LibHandheld.Contracts;
using LibHandheld.Families.Acer;

namespace LibHandheld;

/// <summary>Firmware update providers for the models whose makers publish firmware feeds.</summary>
public static class HandheldFirmware
{
    /// <summary>The provider for an exact detected model.</summary>
    /// <param name="definition">The detected definition.</param>
    /// <param name="identity">The identity it was detected from; its BIOS and product facts select the feeds.</param>
    /// <returns>The provider, or null when the model has no supported firmware feed.</returns>
    public static IHandheldFirmwareProvider? ProviderFor(HandheldDefinition definition, DeviceIdentitySnapshot identity)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(identity);
        return definition.FamilyId == AcerModels.FamilyId ? new AcerFirmwareProvider(identity) : null;
    }
}
