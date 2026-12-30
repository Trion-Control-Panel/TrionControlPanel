using System.Threading.Channels;
using Trion.Core.Services.Repack;
using SdkRepack = Trion.Plugins.Sdk.Repack;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="RepackManager"/> to plugins through the stable
/// <see cref="SdkRepack.IRepackManager"/> contract, bridging progress channels.
/// </summary>
public sealed class PluginRepackManagerAdapter : SdkRepack.IRepackManager
{
    private readonly RepackManager _inner;

    public PluginRepackManagerAdapter(RepackManager inner) => _inner = inner;

    public Task<IReadOnlyList<SdkRepack.InstalledRepackInfo>> GetInstalledAsync(CancellationToken ct = default) =>
        _inner.GetInstalledAsync(ct);

    public Task<string> GetAccountTierAsync(CancellationToken ct = default) => _inner.GetAccountTierAsync(ct);

    public Task<SdkRepack.RepackChangelog?> GetChangelogAsync(string slug, CancellationToken ct = default) =>
        _inner.GetChangelogAsync(slug, ct);

    public Task ReinstallAsync(
        string slug, ChannelWriter<SdkRepack.RepackInstallProgress> progress, CancellationToken ct = default) =>
        RepackProgressBridge.RunAsync(w => _inner.ReinstallAsync(slug, w, ct), progress, ct);

    public Task ReinstallAsync(
        string slug, bool keepConfigs, ChannelWriter<SdkRepack.RepackInstallProgress> progress, CancellationToken ct = default) =>
        RepackProgressBridge.RunAsync(w => _inner.ReinstallAsync(slug, w, ct, keepConfigs), progress, ct);

    public Task<SdkRepack.RepackOperationResult> ClearDatabasesAsync(string slug, CancellationToken ct = default) =>
        _inner.ClearDatabasesAsync(slug, ct);

    public Task UninstallAsync(
        string slug, bool dropDatabases, ChannelWriter<SdkRepack.RepackInstallProgress> progress,
        CancellationToken ct = default) =>
        RepackProgressBridge.RunAsync(w => _inner.UninstallAsync(slug, dropDatabases, w, ct), progress, ct);

    public Task<SdkRepack.GameClientSettings?> GetGameClientAsync(string expansion, CancellationToken ct = default) =>
        _inner.GetGameClientAsync(expansion, ct);

    public Task SaveGameClientAsync(SdkRepack.GameClientSettings settings, CancellationToken ct = default) =>
        _inner.SaveGameClientAsync(settings, ct);

    public Task ExtractClientDataAsync(
        string slug, ChannelWriter<SdkRepack.RepackInstallProgress> progress, CancellationToken ct = default) =>
        RepackProgressBridge.RunAsync(w => _inner.ExtractClientDataAsync(slug, w, ct), progress, ct);

    public Task ImportGameDataAsync(
        string slug, SdkRepack.GameDataSource source, ChannelWriter<SdkRepack.RepackInstallProgress> progress, CancellationToken ct = default) =>
        RepackProgressBridge.RunAsync(w => _inner.ImportGameDataAsync(slug, source, w, ct), progress, ct);

    public Task<bool> UseSharedGameDataAsync(string slug, CancellationToken ct = default) => _inner.UseSharedGameDataAsync(slug, ct);

    public Task<string?> GetRealmAddressAsync(string slug, CancellationToken ct = default) => _inner.GetRealmAddressAsync(slug, ct);

    public Task<SdkRepack.RepackOperationResult> SetRealmAddressAsync(string slug, string address, CancellationToken ct = default) =>
        _inner.SetRealmAddressAsync(slug, address, ct);
}
