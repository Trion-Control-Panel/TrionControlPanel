namespace Trion.Web.Window;

/// <summary>
/// The tray icon, as in Trion Desktop: double-click opens the window; right-click opens Trion's tray panel
/// (<see cref="TrayPanel"/>): the services and game servers (refreshed when it opens), Start all / Stop all,
/// start with Windows, keep running in the tray, Open and Exit. Notifications appear as Windows notifications
/// from here; clicking one opens the window on its page.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon  _icon  = new() { Text = "Trion Control Panel" };
    private readonly TrayPanel   _panel = new();
    private readonly WindowLink  _link;
    private readonly WindowPrefs _prefs;
    private readonly string      _exe;
    private string? _clickUrl;

    public TrayIcon(Icon? icon, WindowLink link, WindowPrefs prefs, string installExe,
                    Action<string?> open, Action exit)
    {
        _link  = link;
        _prefs = prefs;
        _exe   = installExe;

        _panel.OpenClicked     += () => open(null);
        _panel.ExitClicked     += exit;
        _panel.StartAllClicked += async () => await RunAsync(start: true);
        _panel.StopAllClicked  += async () => await RunAsync(start: false);
        _panel.StartWithWindowsChanged += on =>
        {
            try { WindowPrefs.SetStartWithWindows(on, _exe); }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Show("Trion", $"Could not change the start with Windows setting: {e.Message}");
            }
        };
        _panel.CloseToTrayChanged += on => { _prefs.CloseToTray = on; _prefs.Save(); };

        _icon.Icon               = icon ?? SystemIcons.Application;
        _icon.DoubleClick       += (_, _) => open(null);
        _icon.MouseUp           += async (_, e) => { if (e.Button == MouseButtons.Right) await OpenPanelAsync(); };
        _icon.BalloonTipClicked += (_, _) => open(_clickUrl);
        _icon.Visible            = true;
    }

    /// <summary>A Windows notification; clicking it opens the window on <paramref name="url"/>.</summary>
    public void Show(string title, string body, string? url = null, ToolTipIcon kind = ToolTipIcon.Info)
    {
        _clickUrl = url;
        _icon.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(body) ? " " : body, kind);
    }

    // Opens at once with what it knows, then fills in the status
    private async Task OpenPanelAsync()
    {
        _panel.StartWithWindows = WindowPrefs.StartWithWindows;
        _panel.CloseToTray      = _prefs.CloseToTray;
        _panel.SetStatus([new TrayPanel.StatusRow("Checking...", "", "Neutral")], null, false, false);
        _panel.ShowAt(Cursor.Position);
        await RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        if (!_link.IsLinked)
        {
            _panel.SetStatus([new TrayPanel.StatusRow("Sign in inside the Trion window once", "", "Neutral")],
                             "Status shows here after the first sign-in", false, false);
            return;
        }
        var status = await _link.GetStatusAsync();
        if (status is null)
        {
            _panel.SetStatus([new TrayPanel.StatusRow("Trion Control Panel", "not answering", "Down")], null, false, false);
            return;
        }
        var rows = status.Services.Concat(status.Servers).Select(l => new TrayPanel.StatusRow(l.Name, l.Text, l.State)).ToList();
        if (status.Servers.Count == 0) rows.Add(new TrayPanel.StatusRow("No game servers yet", "", "Neutral"));
        var running = status.Servers.Count(s => s.Active);
        var summary = status.Servers.Count == 0 ? "No game servers installed"
                    : $"{running} of {status.Servers.Count} game servers running";
        _panel.SetStatus(rows, summary, status.Servers.Any(s => !s.Active), status.Servers.Any(s => s.Active));
    }

    private async Task RunAsync(bool start)
    {
        Show("Trion", start ? "Starting all servers..." : "Stopping all servers...");
        var errors = await _link.RunAsync(start);
        if (errors.Count == 0) Show("Trion", start ? "All servers are starting." : "All servers stopped.");
        else Show("Trion", string.Join("\n", errors), kind: ToolTipIcon.Warning);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _panel.Dispose();
    }
}
