namespace Trion.Plugins.Sdk;

/// <summary>
/// Singleton service plugins use to add to the host's UI: side-panel pages and buttons,
/// top-panel buttons, panels at the top, bottom or side, Settings tabs, push notification
/// topics and background tasks.
/// Everything is registered during <see cref="ITrionPlugin.ConfigureServices"/> and
/// removed again when the module is removed.
///
/// The members after <see cref="Items"/> are new in SDK 2.2 (the footer panel in 2.3, panels and
/// side-panel buttons in 2.6); they have empty default
/// implementations, so a module built against 2.2 still loads on an older host
/// (those additions just do not show there).
/// </summary>
public interface IPluginNavRegistry
{
    /// <summary>A page in the side panel.</summary>
    void Register(PluginNavItem item);

    IReadOnlyList<PluginNavItem> Items { get; }

    /// <summary>A button in the top panel.</summary>
    void RegisterHeaderAction(PluginHeaderAction action) { }

    /// <summary>A panel in the bottom bar.</summary>
    void RegisterFooterPanel(PluginFooterPanel panel) { }

    /// <summary>A panel at the top, the bottom or the side of every page, or a card on the Dashboard. SDK 2.6.</summary>
    void RegisterPanel(PluginPanel panel) { }

    /// <summary>
    /// The panels every installed module added for one place, in order: for a module that
    /// shows other modules' panels itself (the Dashboard shows <see cref="PanelPlacement.Dashboard"/>).
    /// SDK 2.6.
    /// </summary>
    IReadOnlyList<PluginPanel> GetPanels(PanelPlacement placement) => [];

    /// <summary>Raised when a module adds or removes anything (installed or removed while Trion runs). SDK 2.6.</summary>
    event Action? Changed { add { } remove { } }

    /// <summary>A button in the side panel that opens a component of the module in a dialog. SDK 2.6.</summary>
    void RegisterNavButton(PluginNavButton button) { }

    /// <summary>A dialog Trion opens right after the module is installed, to set it up. SDK 2.6.</summary>
    void RegisterSetup(PluginSetup setup) { }

    /// <summary>A tab in Settings.</summary>
    void RegisterSettingsTab(PluginSettingsTab tab) { }

    /// <summary>A kind of push notification the user can switch on in Settings → Notifications.</summary>
    void RegisterNotificationTopic(PluginNotificationTopic topic) { }

    /// <summary>Background work that runs while the module is loaded.</summary>
    void RegisterBackgroundTask(PluginBackgroundTask task) { }
}
