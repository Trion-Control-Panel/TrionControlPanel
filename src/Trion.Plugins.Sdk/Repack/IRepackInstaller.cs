using System.Threading.Channels;

namespace Trion.Plugins.Sdk.Repack;

/// <summary>
/// Downloads and installs a pre-built repack from the host's repack catalog.
/// Never exposes raw process-launch access -- installation is download +
/// extract (+ database setup where the host platform supports it).
/// </summary>
public interface IRepackInstaller
{
    Task<IReadOnlyList<RepackCatalogEntry>> GetCatalogAsync(CancellationToken ct = default);

    Task InstallAsync(
        RepackCatalogEntry                   entry,
        string                                installDirectory,
        ChannelWriter<RepackInstallProgress> progress,
        CancellationToken                    ct = default);

    /// <summary>
    /// The folder the host suggests for <paramref name="entry"/>: one Trion may write to (as a Linux
    /// service only its data folder, /var/lib/trion). Empty when the host suggests none. SDK 2.6.
    /// </summary>
    string DefaultInstallDirectory(RepackCatalogEntry entry) => "";
}
