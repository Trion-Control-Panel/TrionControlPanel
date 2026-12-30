using System.Threading.Channels;
using CoreRepack = Trion.Core.Services.Repack;
using SdkRepack = Trion.Plugins.Sdk.Repack;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="CoreRepack.RepackInstaller"/> to plugins through
/// the stable <see cref="SdkRepack.IRepackInstaller"/> contract, mapping DTOs and
/// bridging progress events between the two channel types.
/// </summary>
public sealed class PluginRepackInstallerAdapter : SdkRepack.IRepackInstaller
{
    private readonly CoreRepack.RepackInstaller _inner;

    public PluginRepackInstallerAdapter(CoreRepack.RepackInstaller inner) => _inner = inner;

    public async Task<IReadOnlyList<SdkRepack.RepackCatalogEntry>> GetCatalogAsync(CancellationToken ct = default)
    {
        var catalog = await _inner.GetCatalogAsync(ct);
        return catalog.Select(Map).ToArray();
    }

    public Task InstallAsync(
        SdkRepack.RepackCatalogEntry                   entry,
        string                                         installDirectory,
        ChannelWriter<SdkRepack.RepackInstallProgress> progress,
        CancellationToken                              ct = default) =>
        RepackProgressBridge.RunAsync(
            writer => _inner.InstallAsync(MapBack(entry), installDirectory, writer, ct), progress, ct);

    // Trion's data folder/repacks/<slug>: next to the program on Windows, /var/lib/trion as a Linux service
    public string DefaultInstallDirectory(SdkRepack.RepackCatalogEntry entry)
    {
        var name = new string(entry.Slug.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return Trion.Core.Setup.TrionPaths.Data("repacks", name.Length == 0 ? "repack" : name);
    }

    private static SdkRepack.RepackCatalogEntry Map(CoreRepack.RepackCatalogEntry e) => new(
        Slug:             e.Slug,
        Name:             e.Name,
        EmulatorId:       e.EmulatorId,
        EmulatorName:     e.EmulatorName,
        Expansion:        e.Expansion,
        AccessType:       e.AccessType,
        Branch:           e.Branch,
        ServerExecutable: e.ServerExecutable,
        AuthExecutable:   e.AuthExecutable,
        Version:          e.Version ?? "",
        DownloadUrl:      e.DownloadUrl,
        DownloadCount:    e.DownloadCount);

    private static CoreRepack.RepackCatalogEntry MapBack(SdkRepack.RepackCatalogEntry e) => new()
    {
        Slug             = e.Slug,
        Name             = e.Name,
        EmulatorId       = e.EmulatorId,
        EmulatorName     = e.EmulatorName,
        Expansion        = e.Expansion,
        AccessType       = e.AccessType,
        Branch           = e.Branch,
        ServerExecutable = e.ServerExecutable,
        AuthExecutable   = e.AuthExecutable,
        Version          = e.Version,
        DownloadUrl      = e.DownloadUrl,
        DownloadCount    = e.DownloadCount,
    };
}
