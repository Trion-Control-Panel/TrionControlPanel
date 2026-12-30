namespace Trion.Plugins.Sdk;

/// <summary>
/// A button in the top panel. With <see cref="Href"/> it links to a page (usually one of the
/// module's own); with <see cref="Component"/> the host renders that component in its place
/// instead (for a menu or a popup of your own). Use MudBlazor icon strings for <see cref="Icon"/>.
/// </summary>
public sealed record PluginHeaderAction(
    string  Label,
    string  Icon,
    string? Href      = null,
    Type?   Component = null,
    int     Order     = 100);

/// <summary>
/// A panel in the bar along the bottom of the window (like Trion Desktop's server bar).
/// <see cref="Component"/> is a Razor component of the module, without parameters; keep it
/// one row high. The bar only shows while at least one module adds a panel. SDK 2.3.
/// </summary>
public sealed record PluginFooterPanel(
    Type Component,
    int  Order = 100);

/// <summary>Where a <see cref="PluginPanel"/> goes. SDK 2.6.</summary>
public enum PanelPlacement
{
    /// <summary>A bar under the top panel, across the page area.</summary>
    Top,
    /// <summary>The bar along the bottom of the window (the same bar as <see cref="PluginFooterPanel"/>).</summary>
    Bottom,
    /// <summary>A column on the right of the page area (below the page on narrow screens).</summary>
    Side,
    /// <summary>
    /// A card on the Dashboard (shown by the Dashboard module, next to Disk space), not on
    /// every page. The Dashboard draws the card with <see cref="PluginPanel.Title"/>,
    /// <see cref="PluginPanel.Icon"/> and <see cref="PluginPanel.Href"/>; the component brings
    /// the card's content. Shown only while the module is installed. SDK 2.6.
    /// </summary>
    Dashboard,
}

/// <summary>
/// A panel of the module's that stays visible on every page: at the top, the bottom or the
/// side (<see cref="PanelPlacement"/>). <see cref="Component"/> is a Razor component of the
/// module, without parameters. Top and bottom panels are one row high; a side panel is a
/// card in the side column, with <see cref="Title"/> and <see cref="Icon"/> as its heading
/// when given (and <see cref="Href"/>, a link in that heading, e.g. to the module's page).
/// <see cref="PanelPlacement.Dashboard"/> puts the card on the Dashboard instead of every page.
/// The host draws the panel itself, so the component only brings its content. SDK 2.6.
/// </summary>
public sealed record PluginPanel(
    Type           Component,
    PanelPlacement Placement,
    string?        Title = null,
    string?        Icon  = null,
    int            Order = 100,
    string?        Href  = null);

/// <summary>
/// A button in the side panel (the left menu) that is not a page: clicking it opens
/// <see cref="Component"/> (a Razor component of the module, no parameters) in a dialog
/// titled <see cref="Label"/>. For a page, use <see cref="PluginNavItem"/>. SDK 2.6.
/// </summary>
public sealed record PluginNavButton(
    string Label,
    string Icon,
    Type   Component,
    int    Order = 100);

/// <summary>
/// What the module needs set up first: right after the module is installed from Modules → Browse,
/// Trion opens <see cref="Component"/> (a Razor component of the module, no parameters) in a
/// dialog titled <see cref="Title"/>. The component can take the dialog as a cascading
/// <c>IMudDialogInstance</c> to close it. Not shown on a module update or at startup. SDK 2.6.
/// </summary>
public sealed record PluginSetup(
    string Title,
    Type   Component);

/// <summary>
/// A page in Settings. <see cref="Component"/> (a Razor component of the module, no
/// parameters) is its content; <see cref="Key"/> is its <c>?tab=</c> value, lowercase.
/// Settings lists its pages in a sidebar: pages with the same <see cref="Group"/> appear
/// together under that heading (e.g. "Infrastructure": Installation, Configuration,
/// Certificates); pages without one are listed under "Modules". Group is new in SDK 2.5.
/// </summary>
public sealed record PluginSettingsTab(
    string  Key,
    string  Label,
    string  Icon,
    Type    Component,
    int     Order,
    string? Group)
{
    /// <summary>The SDK 2.2 form (no group); kept so modules built against it still load.</summary>
    public PluginSettingsTab(string Key, string Label, string Icon, Type Component, int Order = 100)
        : this(Key, Label, Icon, Component, Order, null) { }
}

/// <summary>
/// Something a module can send push notifications about. It is listed in Settings →
/// Notifications, where the user switches it on or off. Send with
/// <see cref="Notifications.IPushNotifier.NotifyAsync"/> and the same <see cref="Key"/>
/// (e.g. "community.news").
/// </summary>
public sealed record PluginNotificationTopic(
    string Key,
    string Label,
    string Description,
    bool   DefaultOn = true);

/// <summary>
/// Work that runs in the background while the module is loaded: started when the module
/// loads (at startup or when it is installed), cancelled through the token when it is
/// removed or Trion stops. <see cref="Run"/> gets the host's services (resolve the SDK
/// interfaces from it). An exception ends the task and is logged; it is not restarted.
/// </summary>
public sealed record PluginBackgroundTask(
    string                                        Name,
    Func<IServiceProvider, CancellationToken, Task> Run);
