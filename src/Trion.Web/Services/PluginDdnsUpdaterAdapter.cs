using CoreServices = Trion.Core.Abstractions.Services;
using SdkDdns = Trion.Plugins.Sdk.Ddns;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="CoreServices.IDdnsUpdater"/> to plugins through
/// the stable <see cref="SdkDdns.IDdnsUpdater"/> contract.
/// </summary>
public sealed class PluginDdnsUpdaterAdapter : SdkDdns.IDdnsUpdater
{
    private readonly CoreServices.IDdnsUpdater _inner;

    public PluginDdnsUpdaterAdapter(CoreServices.IDdnsUpdater inner) => _inner = inner;

    public Task UpdateNowAsync(CancellationToken ct = default) => _inner.ForceUpdateAsync(ct);   // the module's Update now

    public async Task<SdkDdns.DdnsUpdateResult?> GetLastResultAsync()
    {
        var r = await _inner.GetLastResultAsync();
        return r is null ? null : new SdkDdns.DdnsUpdateResult(r.Success, r.NewIp, r.Timestamp, r.ErrorMessage);
    }
}
