using Trion.Core.Abstractions.Settings;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Web.Services;

/// <summary>SDK <see cref="IPluginSettings"/>: module settings live in the settings database as "module:&lt;key&gt;".</summary>
public sealed class PluginSettingsAdapter(ISettingsRepository settings) : IPluginSettings
{
    public Task<T?> GetAsync<T>(string key, CancellationToken ct = default) =>
        settings.GetAsync<T>("module:" + key, ct);

    public Task SetAsync<T>(string key, T value, CancellationToken ct = default) =>
        settings.SetAsync("module:" + key, value, ct);
}
