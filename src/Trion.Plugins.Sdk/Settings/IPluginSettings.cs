namespace Trion.Plugins.Sdk.Settings;

/// <summary>
/// Small persistent settings for modules, stored by the host (JSON per key). Prefix your
/// keys with your module's slug, e.g. "community.news.interval". Kept when the module is
/// removed, so a reinstall finds them again.
/// </summary>
public interface IPluginSettings
{
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);

    Task SetAsync<T>(string key, T value, CancellationToken ct = default);
}
