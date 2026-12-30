using Trion.Plugins.Sdk;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="ThemeState"/> to plugins through the stable
/// <see cref="IThemeState"/> contract, resolving the current color entry's
/// accent hexes so plugins never need <see cref="TrionThemes"/> directly.
/// Scoped -- one instance per Blazor circuit, matching <see cref="ThemeState"/>.
/// </summary>
public sealed class PluginThemeStateAdapter : IThemeState, IDisposable
{
    private readonly ThemeState _inner;

    public PluginThemeStateAdapter(ThemeState inner)
    {
        _inner = inner;
        _inner.OnChanged += RaiseChanged;
    }

    public string CurrentColorId => _inner.CurrentColorId;
    public bool   IsDark         => _inner.IsDark;

    public string PrimaryColor => Accent.Primary;

    // The theme's own info color, which also contrasts with its accent in charts
    public string InfoColor => Accent.Info;

    private TrionColorAccent Accent
    {
        get
        {
            var entry = TrionThemes.Get(_inner.CurrentColorId);
            return _inner.IsDark ? entry.Dark : entry.Light;
        }
    }

    public event Action? OnChanged;

    private void RaiseChanged() => OnChanged?.Invoke();

    public void Dispose() => _inner.OnChanged -= RaiseChanged;
}
