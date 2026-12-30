using Trion.Core.Abstractions.Settings;

namespace Trion.Web.Services;

/// <summary>How the login page looks (Settings -> Appearance).</summary>
public enum LoginStyle
{
    /// <summary>The portal scene, and "Step through the portal" before the login form.</summary>
    PortalIntro,
    /// <summary>The portal scene, straight to the login form.</summary>
    Portal,
    /// <summary>A plain login card on the theme's background: no scene, no animation.</summary>
    Plain,
}

/// <summary>
/// The login page's look: the animated portal (with or without its intro) or a plain card. A
/// global setting (Settings -> Appearance), the portal with its intro by default; the login page
/// reads it before anyone is signed in.
/// </summary>
public static class LoginPortal
{
    public const string StyleKey = "appearance:login_style";
    /// <summary>The setting before there were three styles: intro on or off.</summary>
    public const string IntroKey = "appearance:login_portal_intro";

    public static async Task<LoginStyle> StyleAsync(ISettingsRepository settings, CancellationToken ct = default)
    {
        if (Enum.TryParse<LoginStyle>(await settings.GetAsync<string>(StyleKey, ct), ignoreCase: true, out var style)
            && Enum.IsDefined(style))
            return style;
        return await settings.GetAsync<bool?>(IntroKey, ct) == false ? LoginStyle.Portal : LoginStyle.PortalIntro;
    }

    public static Task SetStyleAsync(ISettingsRepository settings, LoginStyle style, CancellationToken ct = default) =>
        settings.SetAsync(StyleKey, style.ToString(), ct);
}
