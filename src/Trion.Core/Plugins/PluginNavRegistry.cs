using System.Reflection;
using Trion.Plugins.Sdk;

namespace Trion.Core.Plugins;

/// <summary>
/// Everything modules add to the UI: side-panel pages and buttons, top-panel buttons, panels (top, bottom,
/// side), setup dialogs, Settings tabs,
/// notification topics and background tasks. Kept per owner (the module's DLL path), so a
/// module unloaded while Trion runs takes all of it with it. Each entry also carries the module's assembly:
/// the titles a module registers are English, and the host looks them up in that module's translations
/// where it shows them (<see cref="AssemblyOf"/>).
/// </summary>
public sealed class PluginNavRegistry : IPluginNavRegistry
{
    private readonly List<(string? Owner, Assembly? Assembly, object Item)> _items = [];
    private readonly Lock _gate = new();

    /// <summary>Raised when anything is added or removed.</summary>
    public event Action? Changed;

    public void Register(PluginNavItem item)                         => Add(null, null, item);
    public void RegisterHeaderAction(PluginHeaderAction action)      => Add(null, null, action);
    public void RegisterFooterPanel(PluginFooterPanel panel)         => Add(null, null, panel);
    public void RegisterPanel(PluginPanel panel)                     => Add(null, null, panel);
    public void RegisterNavButton(PluginNavButton button)            => Add(null, null, button);
    public void RegisterSetup(PluginSetup setup)                     => Add(null, null, setup);
    public void RegisterSettingsTab(PluginSettingsTab tab)           => Add(null, null, tab);
    public void RegisterNotificationTopic(PluginNotificationTopic t) => Add(null, null, t);
    public void RegisterBackgroundTask(PluginBackgroundTask task)    => Add(null, null, task);

    public IReadOnlyList<PluginNavItem> Items =>
        [.. Of<PluginNavItem>().OrderBy(i => i.Order).ThenBy(i => i.Label)];

    public IReadOnlyList<PluginHeaderAction> HeaderActions =>
        [.. Of<PluginHeaderAction>().OrderBy(a => a.Order).ThenBy(a => a.Label)];

    public IReadOnlyList<PluginNavButton> NavButtons =>
        [.. Of<PluginNavButton>().OrderBy(b => b.Order).ThenBy(b => b.Label)];

    /// <summary>The setup dialog the module loaded from <paramref name="owner"/> (its DLL path) asked for, if any.</summary>
    public PluginSetup? SetupFor(string owner)
    {
        lock (_gate)
            return _items.Where(i => string.Equals(i.Owner, owner, StringComparison.OrdinalIgnoreCase))
                         .Select(i => i.Item).OfType<PluginSetup>().FirstOrDefault();
    }

    /// <summary>The panels for one place. Bottom includes the older <see cref="PluginFooterPanel"/>s.</summary>
    public IReadOnlyList<PluginPanel> Panels(PanelPlacement placement)
    {
        var panels = Of<PluginPanel>().Where(p => p.Placement == placement);
        if (placement == PanelPlacement.Bottom)
            panels = panels.Concat(Of<PluginFooterPanel>().Select(f => new PluginPanel(f.Component, PanelPlacement.Bottom, Order: f.Order)));
        return [.. panels.OrderBy(p => p.Order)];
    }

    public IReadOnlyList<PluginPanel> GetPanels(PanelPlacement placement) => Panels(placement);

    public IReadOnlyList<PluginSettingsTab> SettingsTabs =>
        [.. Of<PluginSettingsTab>().OrderBy(t => t.Order).ThenBy(t => t.Label)];

    public IReadOnlyList<PluginNotificationTopic> NotificationTopics =>
        [.. Of<PluginNotificationTopic>().OrderBy(t => t.Label)];

    /// <summary>Background tasks with the module that registered them (null: the host).</summary>
    public IReadOnlyList<(string? Owner, PluginBackgroundTask Task)> BackgroundTasks
    {
        get
        {
            lock (_gate)
                return [.. _items.Where(i => i.Item is PluginBackgroundTask)
                                 .Select(i => (i.Owner, (PluginBackgroundTask)i.Item))];
        }
    }

    /// <summary>The registry a module's <c>ConfigureServices</c> gets: what it adds is recorded under <paramref name="owner"/>.</summary>
    public IPluginNavRegistry For(string owner, Assembly? assembly = null) => new Owned(this, owner, assembly);

    /// <summary>
    /// The assembly of the module that registered <paramref name="registration"/> (the very object the lists
    /// here hand out), or null: the host's own, or unknown.
    /// </summary>
    public Assembly? AssemblyOf(object registration)
    {
        lock (_gate)
            return _items.FirstOrDefault(i => ReferenceEquals(i.Item, registration)).Assembly;
    }

    /// <summary>Removes everything <paramref name="owner"/> registered.</summary>
    public void RemoveOwner(string owner)
    {
        int removed;
        lock (_gate)
            removed = _items.RemoveAll(i => string.Equals(i.Owner, owner, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Changed?.Invoke();
    }

    private List<T> Of<T>()
    {
        lock (_gate) return [.. _items.Select(i => i.Item).OfType<T>()];
    }

    private void Add(string? owner, Assembly? assembly, object item)
    {
        lock (_gate) _items.Add((owner, assembly, item));
        Changed?.Invoke();
    }

    private sealed class Owned(PluginNavRegistry inner, string owner, Assembly? assembly) : IPluginNavRegistry
    {
        public void Register(PluginNavItem item)                         => inner.Add(owner, assembly, item);
        public void RegisterHeaderAction(PluginHeaderAction action)      => inner.Add(owner, assembly, action);
        public void RegisterFooterPanel(PluginFooterPanel panel)         => inner.Add(owner, assembly, panel);
        public void RegisterPanel(PluginPanel panel)                     => inner.Add(owner, assembly, panel);
        public void RegisterNavButton(PluginNavButton button)            => inner.Add(owner, assembly, button);
        public void RegisterSetup(PluginSetup setup)                     => inner.Add(owner, assembly, setup);
        public void RegisterSettingsTab(PluginSettingsTab tab)           => inner.Add(owner, assembly, tab);
        public void RegisterNotificationTopic(PluginNotificationTopic t) => inner.Add(owner, assembly, t);
        public void RegisterBackgroundTask(PluginBackgroundTask task)    => inner.Add(owner, assembly, task);
        public IReadOnlyList<PluginNavItem> Items => inner.Items;
        public IReadOnlyList<PluginPanel> GetPanels(PanelPlacement placement) => inner.Panels(placement);
        public event Action? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
    }
}
