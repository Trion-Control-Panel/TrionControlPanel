using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Trion.Web.Window;

/// <summary>
/// The Trion window: a WebView2 showing the local Trion Control Panel. Links to other sites open
/// in the default browser; when Trion Control Panel restarts (e.g. while updating) the window
/// shows "Reconnecting..." and reloads by itself. Like Trion Desktop it lives in the tray
/// (<see cref="TrayIcon"/>): closing keeps it there, notifications become Windows
/// notifications, and with --tray (start with Windows) it starts hidden. It draws its own frame in Trion's
/// look (<see cref="TitleBar"/>, a thin border); Windows still moves, snaps and resizes it.
/// </summary>
internal sealed class MainForm : Form
{
    private static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trion", "Window");
    private static readonly string BoundsFile = Path.Combine(DataDir, "window.json");

    private readonly TrionServer             _server;
    private readonly WebView2                _web     = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Panel                   _overlay = new() { Dock = DockStyle.Fill };
    private readonly Label                   _brand   = new() { Text = "TRION", AutoSize = true };
    private readonly Label                   _status  = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Button                  _retry   = new() { Text = "Try again", AutoSize = true, Visible = false };
    private readonly System.Windows.Forms.Timer _reconnect = new() { Interval = 3000 };
    private readonly CancellationTokenSource _cts     = new();
    private readonly WindowPrefs             _prefs   = WindowPrefs.Load();
    private readonly WindowLink              _link;
    private readonly TrayIcon                _tray;
    private readonly TitleBar                _titleBar;
    private const int Frame = 5;   // the edge Windows resizes the window from
    private bool    _startHidden, _exiting;
    private string? _pendingUrl;

    public MainForm(TrionServer server, bool startHidden = false)
    {
        _server      = server;
        _startHidden = startHidden;
        TrionStyle.Load(_prefs.Theme);   // the last theme the page sent, until it sends one again
        _link        = new WindowLink(server.Url);
        var installExe = Path.Combine(server.InstallDir, "Trion.exe");
        _tray = new TrayIcon(LoadIcon(), _link, _prefs,
                             File.Exists(installExe) ? installExe : Environment.ProcessPath ?? installExe,
                             ShowFromTray, ExitApp);
        _link.Notification += n => BeginInvokeSafe(() => _tray.Show(n.Title, n.Body, n.Url));
        _link.Unlinked     += () => BeginInvokeSafe(PostLinkState);

        Text            = "Trion Control Panel";
        Icon            = LoadIcon();
        FormBorderStyle = FormBorderStyle.None;   // Trion's own title bar and border instead of Windows'
        Padding         = new Padding(Frame);
        DoubleBuffered  = true;
        _titleBar       = new TitleBar(this, Icon);
        MinimumSize   = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Size          = new Size(1400, 900);
        LoadSavedBounds();

        // The screen while Trion Control Panel starts or reconnects, in Trion's look
        _brand.Font      = new Font("Segoe UI Semibold", 26f);
        _status.Font     = new Font("Segoe UI", 11f);
        _status.Padding  = new Padding(40, 70, 40, 0);
        _retry.Font      = new Font("Segoe UI Semibold", 10f);
        _retry.FlatStyle = FlatStyle.Flat;
        _retry.Padding   = new Padding(14, 4, 14, 4);
        _retry.Cursor    = Cursors.Hand;
        _retry.Click    += async (_, _) => await StartAsync();
        _overlay.Controls.Add(_brand);
        _overlay.Controls.Add(_retry);
        _overlay.Controls.Add(_status);
        _overlay.Resize += (_, _) => LayoutOverlay();
        Restyle();
        TrionStyle.Changed += () => BeginInvokeSafe(Restyle);

        Controls.Add(_web);
        Controls.Add(_overlay);
        Controls.Add(_titleBar);   // added last: docked first, along the top

        Resize     += (_, _) => { Padding = new Padding(WindowState == FormWindowState.Maximized ? 0 : Frame); Invalidate(); };
        Activated  += (_, _) => Invalidate();
        Deactivate += (_, _) => Invalidate();

        _reconnect.Tick += async (_, _) => await TryReconnectAsync();

        Shown         += async (_, _) => await StartAsync();
        FormClosing   += OnFormClosing;
        FormClosed    += (_, _) => { _tray.Dispose(); _link.Dispose(); };
        HandleCreated += (_, _) =>
        {
            TrionStyle.StyleTitleBar(Handle);
            _ = Task.Run(() => _link.ListenAsync(_cts.Token));
            // Started hidden (with Windows): bring Trion Control Panel up for the notifications
            if (_startHidden) _ = _server.EnsureRunningAsync(new Progress<string>(_ => { }), _cts.Token);
        };
    }

    // -- Look ------------------------------------------------------------------------

    // Trion's colours on everything Windows draws (title bar) and the start screen
    private void Restyle()
    {
        BackColor                   = TrionStyle.Panel;   // the frame around the page
        _titleBar.Invalidate();
        _overlay.BackColor          = TrionStyle.Background;
        _brand.ForeColor            = TrionStyle.Accent;
        _brand.BackColor            = TrionStyle.Background;
        _status.ForeColor           = TrionStyle.TextMuted;
        _status.BackColor           = TrionStyle.Background;
        _retry.ForeColor            = TrionStyle.Text;
        _retry.BackColor            = TrionStyle.Surface;
        _retry.FlatAppearance.BorderColor        = TrionStyle.Accent;
        _retry.FlatAppearance.MouseOverBackColor = TrionStyle.Mix(TrionStyle.Surface, TrionStyle.Accent, 0.18);
        _web.DefaultBackgroundColor = TrionStyle.Background;   // no white flash before the page draws
        if (IsHandleCreated) TrionStyle.StyleTitleBar(Handle);
        LayoutOverlay();
        Invalidate(true);
    }

    // -- The frame (borderless: Windows' own frame is replaced) ---------------------------------

    // The frame around the page: the panel colour, a 1 px line in the accent while the window is active
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (WindowState == FormWindowState.Maximized) return;
        var line = ActiveForm == this ? TrionStyle.Mix(TrionStyle.Panel, TrionStyle.Accent, 0.45) : TrionStyle.Border;
        using var pen = new Pen(line);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    // Minimize/maximize boxes and the system menu (taskbar click, Win+arrows, animations), a shadow
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_MINIMIZEBOX = 0x20000, WS_MAXIMIZEBOX = 0x10000, WS_SYSMENU = 0x80000, CS_DROPSHADOW = 0x20000;
            var cp = base.CreateParams;
            cp.Style      |= WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84, WM_GETMINMAXINFO = 0x24;
        switch (m.Msg)
        {
            // Resizing from the edges and corners (the page covers the rest of the window)
            case WM_NCHITTEST when WindowState == FormWindowState.Normal:
                base.WndProc(ref m);
                var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
                bool left = p.X < Frame, right = p.X >= Width - Frame, top = p.Y < Frame, bottom = p.Y >= Height - Frame;
                var hit = (top, bottom, left, right) switch
                {
                    (true, _, true, _)  => 13,   // HTTOPLEFT
                    (true, _, _, true)  => 14,   // HTTOPRIGHT
                    (_, true, true, _)  => 16,   // HTBOTTOMLEFT
                    (_, true, _, true)  => 17,   // HTBOTTOMRIGHT
                    (true, _, _, _)     => 12,   // HTTOP
                    (_, true, _, _)     => 15,   // HTBOTTOM
                    (_, _, true, _)     => 10,   // HTLEFT
                    (_, _, _, true)     => 11,   // HTRIGHT
                    _                   => 0,
                };
                if (hit != 0) m.Result = hit;
                return;

            // Maximized: the screen's working area (the taskbar stays visible), on whichever monitor
            case WM_GETMINMAXINFO:
                base.WndProc(ref m);
                var info   = Marshal.PtrToStructure<MINMAXINFO>(m.LParam);
                var screen = Screen.FromHandle(Handle);
                info.MaxPosition = new POINT { X = screen.WorkingArea.Left - screen.Bounds.Left, Y = screen.WorkingArea.Top - screen.Bounds.Top };
                info.MaxSize     = new POINT { X = screen.WorkingArea.Width, Y = screen.WorkingArea.Height };
                info.MinTrackSize = new POINT { X = MinimumSize.Width, Y = MinimumSize.Height };
                Marshal.StructureToPtr(info, m.LParam, false);
                return;
        }
        base.WndProc(ref m);
    }

    private void LayoutOverlay()
    {
        _brand.Location = new Point((_overlay.Width - _brand.Width) / 2, _overlay.Height / 2 - 70);
        _retry.Location = new Point((_overlay.Width - _retry.Width) / 2, _overlay.Height / 2 + 50);
        _brand.BringToFront();
        _retry.BringToFront();
    }

    // -- Tray ------------------------------------------------------------------------

    // --tray: create the window but keep it hidden until it is opened from the tray
    protected override void SetVisibleCore(bool value)
    {
        if (_startHidden && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    /// <summary>Shows the window (from the tray, a notification or a second start), optionally on a page.</summary>
    public void ShowFromTray(string? url)
    {
        if (url is not null && Uri.TryCreate(_server.Url, url, out var target) && IsTrion(target))
        {
            if (_web.CoreWebView2 is null) _pendingUrl = target.ToString();
            else _web.CoreWebView2.Navigate(target.ToString());
        }
        _startHidden = false;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _prefs.CloseToTray)
        {
            e.Cancel = true;
            SaveBounds();
            Hide();
            if (!_prefs.TrayHintShown)
            {
                _tray.Show("Trion is still running", "It keeps running in the tray. Right-click the Trion icon to exit.");
                _prefs.TrayHintShown = true;
                _prefs.Save();
            }
            return;
        }
        _cts.Cancel();
        SaveBounds();
    }

    private void BeginInvokeSafe(Action action)
    {
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
        catch (InvalidOperationException) { /* closing */ }
    }

    // The page links the window (wwwroot/js/trion-window.js): it says hello, the window says
    // whether it has a key, the page sends one after a sign-in
    private void PostLinkState() =>
        _web.CoreWebView2?.PostWebMessageAsJson($"{{\"type\":\"trion-window\",\"linked\":{(_link.IsLinked ? "true" : "false")}}}");

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) || !IsTrion(source)) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "trion-window-key" && doc.RootElement.TryGetProperty("key", out var k) && k.GetString() is { Length: > 0 } key)
            {
                _link.SetKey(key);
                _tray.Show("Trion", "This window is linked: Trion's notifications now show up here, also from the tray.");
            }
            if (type is "trion-window-hello" or "trion-window-key") PostLinkState();
            if (type == "trion-window-theme")
            {
                string? S(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                TrionStyle.Apply(S("mode") != "light", S("background"), S("surface"), S("panel"), S("text"), S("muted"), S("accent"));
                _prefs.Theme = TrionStyle.Save();
                _prefs.Save();
            }
        }
        catch (JsonException) { }
    }

    // -- Startup ---------------------------------------------------------------------

    private async Task StartAsync()
    {
        _retry.Visible = false;
        ShowStatus($"Connecting to Trion Control Panel at {_server.Url.GetLeftPart(UriPartial.Authority)}...");

        var error = await _server.EnsureRunningAsync(new Progress<string>(ShowStatus), _cts.Token);
        if (error is not null)
        {
            ShowStatus(error);
            _retry.Visible = true;
            return;
        }

        if (_web.CoreWebView2 is null && !await InitWebViewAsync()) return;
        _web.CoreWebView2!.Navigate(_pendingUrl ?? _server.Url.ToString());
        _pendingUrl = null;
    }

    private async Task<bool> InitWebViewAsync()
    {
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowStatus("Trion needs the Microsoft Edge WebView2 Runtime, which is not installed.");
            var answer = MessageBox.Show(this,
                "Trion needs the Microsoft Edge WebView2 Runtime to show its window.\n\n" +
                "Yes: download it from Microsoft now (then start Trion again).\n" +
                "No: open Trion in your web browser instead.",
                "Trion", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
            if (answer == DialogResult.Yes)  OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
            if (answer == DialogResult.No)   OpenExternal(_server.Url.ToString());
            if (answer != DialogResult.Cancel) Close();
            _retry.Visible = true;
            return false;
        }

        Directory.CreateDirectory(DataDir);
        var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(DataDir, "WebView2"));
        await _web.EnsureCoreWebView2Async(env);

        var core = _web.CoreWebView2!;
        core.Settings.IsStatusBarEnabled           = false;
        core.Settings.AreDevToolsEnabled           = Debugger.IsAttached;
        core.Settings.IsGeneralAutofillEnabled     = false;
        core.Settings.IsPasswordAutosaveEnabled    = false;

        core.WebMessageReceived += OnWebMessage;

        core.DocumentTitleChanged += (_, _) =>
            Text = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "Trion Control Panel" : core.DocumentTitle;

        // Trion's own pages stay in the window, everything else goes to the browser
        core.NavigationStarting += (_, e) =>
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && !IsTrion(uri))
            {
                e.Cancel = true;
                OpenExternal(e.Uri);
            }
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && IsTrion(uri)) core.Navigate(e.Uri);
            else OpenExternal(e.Uri);
        };

        // Trion Control Panel uses a self-signed certificate: accept it, but only from this machine
        core.ServerCertificateErrorDetected += (_, e) =>
        {
            if (Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var uri) && uri.IsLoopback)
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
        };

        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess)
            {
                _reconnect.Stop();
                _web.Visible     = true;
                _overlay.Visible = false;
            }
            else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                Disconnected();
            }
        };

        // Blazor shows its own "reconnecting" UI; when the server is gone for good this kicks in
        core.ProcessFailed += (_, _) => Disconnected();
        return true;
    }

    // -- Reconnecting ------------------------------------------------------------------

    private void Disconnected()
    {
        _web.Visible     = false;
        _overlay.Visible = true;
        ShowStatus("Trion Control Panel is not answering (restarting or updating?). Reconnecting...");
        _reconnect.Start();
    }

    private async Task TryReconnectAsync()
    {
        _reconnect.Stop();
        if (await _server.IsUpAsync(_cts.Token)) _web.CoreWebView2?.Navigate(_server.Url.ToString());
        else _reconnect.Start();
    }

    // -- Helpers -----------------------------------------------------------------------

    private bool IsTrion(Uri uri) =>
        uri.Scheme is "about" or "data" or "blob"
        || (uri.IsLoopback && uri.Port == _server.Url.Port)
        || string.Equals(uri.Authority, _server.Url.Authority, StringComparison.OrdinalIgnoreCase)
        // UseHttpsRedirection may move http://localhost:A to https://localhost:B
        || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttps);

    private void ShowStatus(string text)
    {
        _overlay.Visible = true;
        _web.Visible     = false;
        _status.Text     = text;
    }

    private static void OpenExternal(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static Icon? LoadIcon()
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("trion.ico");
        return stream is null ? null : new Icon(stream);
    }

    private sealed record SavedBounds(int X, int Y, int Width, int Height, bool Maximized);

    private void LoadSavedBounds()
    {
        try
        {
            if (!File.Exists(BoundsFile)) return;
            var b = JsonSerializer.Deserialize<SavedBounds>(File.ReadAllText(BoundsFile));
            if (b is null) return;
            var rect = new Rectangle(b.X, b.Y, b.Width, b.Height);
            // Only if it is still on a connected screen
            if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect))) return;
            StartPosition = FormStartPosition.Manual;
            Bounds        = rect;
            if (b.Maximized) WindowState = FormWindowState.Maximized;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // first start or unreadable: keep the default size
        }
    }

    private void SaveBounds()
    {
        try
        {
            var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(BoundsFile, JsonSerializer.Serialize(
                new SavedBounds(r.X, r.Y, r.Width, r.Height, WindowState == FormWindowState.Maximized)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
