namespace LibHandheld.Contracts;

/// <summary>A firmware component a maker publishes updates for.</summary>
public enum FirmwareComponent
{
    /// <summary>The system BIOS, including any embedded-controller image its package carries.</summary>
    SystemBios,

    /// <summary>The built-in controller's own firmware.</summary>
    Controller
}

/// <summary>How a published package reaches the hardware.</summary>
public enum FirmwareInstallMethod
{
    /// <summary>The library flashes it through <see cref="IHandheldFirmwareProvider.FlashControllerAsync" />.</summary>
    DirectFlash,

    /// <summary>The maker's own signed installer applies it; the consumer starts that installer.</summary>
    VendorInstaller
}

/// <summary>Whether the installed firmware is the newest the maker publishes.</summary>
public enum FirmwareAvailability
{
    /// <summary>The installed version could not be read or no package was published.</summary>
    Unknown,

    /// <summary>The installed version is the newest published one or newer.</summary>
    UpToDate,

    /// <summary>The maker publishes a newer version.</summary>
    UpdateAvailable
}

/// <summary>One package as the maker's own feed publishes it.</summary>
/// <param name="Component">The component it updates.</param>
/// <param name="Version">The maker's version text, for example <c>1.05</c>.</param>
/// <param name="ReleaseDate">The published release date, when the feed carries one.</param>
/// <param name="Url">The maker's HTTPS download URL.</param>
/// <param name="Size">The published size in bytes, when known.</param>
/// <param name="Sha256">The published SHA-256 digest in hexadecimal, when the feed carries one.</param>
/// <param name="FileName">A plain file name to store the download under.</param>
/// <param name="Description">The maker's release note, when published.</param>
public sealed record FirmwarePackage(
    FirmwareComponent Component,
    string Version,
    DateOnly? ReleaseDate,
    Uri Url,
    long? Size,
    string? Sha256,
    string FileName,
    string? Description);

/// <summary>The installed and newest published firmware of one component.</summary>
/// <param name="Component">The component.</param>
/// <param name="Name">A display name, for example "Controller firmware".</param>
/// <param name="InstalledVersion">The installed version in the feed's notation, or null when unreadable.</param>
/// <param name="Latest">The newest published package, or null when the feed lists none.</param>
/// <param name="Availability">The comparison of the two.</param>
/// <param name="InstallMethod">How <paramref name="Latest" /> is applied.</param>
/// <param name="Note">A fact the user should know before updating, or null.</param>
public sealed record FirmwareStatus(
    FirmwareComponent Component,
    string Name,
    string? InstalledVersion,
    FirmwarePackage? Latest,
    FirmwareAvailability Availability,
    FirmwareInstallMethod InstallMethod,
    string? Note);

/// <summary>The outcome of one direct controller flash.</summary>
public enum FirmwareFlashOutcome
{
    /// <summary>Nothing was written: a precondition, the image or the device check refused it.</summary>
    NotStarted,

    /// <summary>The flash finished and the controller came back reporting the new version.</summary>
    Confirmed,

    /// <summary>The flash reported success but the new version was not observed before the deadline.</summary>
    Unconfirmed,

    /// <summary>Writing started and failed; the controller's firmware state is unknown.</summary>
    Failed
}

/// <summary>The result of <see cref="IHandheldFirmwareProvider.FlashControllerAsync" />.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">A user-readable explanation.</param>
/// <param name="ObservedVersion">The controller version read after the flash, when one was read.</param>
public sealed record FirmwareFlashResult(FirmwareFlashOutcome Outcome, string Detail, string? ObservedVersion = null);

/// <summary>Reads a model's published firmware and flashes the parts the library can flash itself.</summary>
/// <remarks>
///     Checks only read the maker's public feeds and local version facts. A flash is the consumer's explicit,
///     user-confirmed action: the consumer must first stop the handheld runtime so nothing else holds the
///     controller, keep the machine powered, and start the runtime again afterwards. A failed flash is never
///     retried automatically.
/// </remarks>
public interface IHandheldFirmwareProvider
{
    /// <summary>Reads the installed versions and the maker's newest packages.</summary>
    /// <param name="cancellationToken">Cancels the network reads.</param>
    /// <returns>One status per supported component; a component whose feed failed reports <see cref="FirmwareAvailability.Unknown" /> with a note.</returns>
    Task<IReadOnlyList<FirmwareStatus>> CheckAsync(CancellationToken cancellationToken);

    /// <summary>Flashes a downloaded controller image whose published size and digest the consumer has verified.</summary>
    /// <param name="package">The controller package from the latest check.</param>
    /// <param name="imagePath">The verified local image.</param>
    /// <param name="progress">Receives percentages while writing.</param>
    /// <param name="cancellationToken">Cancels only before writing starts; an active flash always runs to its end.</param>
    /// <returns>The outcome.</returns>
    Task<FirmwareFlashResult> FlashControllerAsync(FirmwarePackage package, string imagePath, IProgress<int>? progress,
        CancellationToken cancellationToken);
}
