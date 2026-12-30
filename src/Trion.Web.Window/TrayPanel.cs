using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Trion.Web.Window;

/// <summary>
/// The tray menu in Trion's look, in place of a Windows menu: a small borderless panel above the tray icon with
/// the brand, the services and game servers (a state dot each), Start all / Stop all, the two switches, Open and
/// Exit. It closes when it loses focus. <see cref="TrayIcon"/> fills it and handles what it does.
/// </summary>
internal sealed class TrayPanel : Form
{
    private const int PanelWidth = 320, Pad = 14;

    public sealed record StatusRow(string Name, string Text, string State);

    private readonly List<Control> _content = [];
    private IReadOnlyList<StatusRow> _status = [];
    private string? _summary;
    private bool _canStart, _canStop;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool StartWithWindows { get; set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool CloseToTray      { get; set; }

    public event Action? OpenClicked, ExitClicked, StartAllClicked, StopAllClicked;
    public event Action<bool>? StartWithWindowsChanged, CloseToTrayChanged;

    public TrayPanel()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar   = false;
        TopMost         = true;
        StartPosition   = FormStartPosition.Manual;
        Width           = PanelWidth;
        Font            = new Font("Segoe UI", 9.5f);
        DoubleBuffered  = true;
        KeyPreview      = true;
        KeyDown        += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        Deactivate     += (_, _) => Hide();
        TrionStyle.Changed += OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => { if (Visible) Build(); });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) TrionStyle.Changed -= OnThemeChanged;
        base.Dispose(disposing);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int CS_DROPSHADOW = 0x20000, WS_EX_TOOLWINDOW = 0x80;
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            cp.ExStyle    |= WS_EX_TOOLWINDOW;   // not in Alt+Tab
            return cp;
        }
    }

    /// <summary>The status lines and what the buttons may do; <paramref name="summary"/> under the brand.</summary>
    public void SetStatus(IReadOnlyList<StatusRow> rows, string? summary, bool canStart, bool canStop)
    {
        (_status, _summary, _canStart, _canStop) = (rows, summary, canStart, canStop);
        if (!Visible) return;
        var bottom = Bottom;
        Build();
        if (_above) Top = bottom - Height;   // grows upwards, away from the taskbar
    }

    private bool _above;

    /// <summary>Opens it above the tray icon (next to <paramref name="cursor"/>), inside the screen's working area.</summary>
    public void ShowAt(Point cursor)
    {
        Build();
        var area = Screen.FromPoint(cursor).WorkingArea;
        var x = Math.Clamp(cursor.X - Width + 24, area.Left + 8, area.Right - Width - 8);
        _above = cursor.Y - Height - 8 >= area.Top;
        var y = _above ? cursor.Y - Height - 8 : cursor.Y + 8;
        Location = new Point(x, Math.Clamp(y, area.Top + 8, area.Bottom - Height - 8));
        Show();
        Activate();
        TrionStyle.RoundCorners(Handle);
    }

    // -- Layout ----------------------------------------------------------------------------

    private void Build()
    {
        SuspendLayout();
        foreach (var c in _content) { Controls.Remove(c); c.Dispose(); }
        _content.Clear();
        BackColor = TrionStyle.Surface;

        var y = Pad;
        y = Add(new Header(_summary), y);
        y = Add(new Divider(), y) ;

        y = Add(new Caption("SERVICES AND SERVERS"), y);
        foreach (var s in _status) y = Add(new StatusLine(s), y);
        y += 6;
        var start = new PillButton("Start all", primary: true)  { Enabled = _canStart };
        var stop  = new PillButton("Stop all",  primary: false) { Enabled = _canStop };
        start.Click += (_, _) => { Hide(); StartAllClicked?.Invoke(); };
        stop.Click  += (_, _) => { Hide(); StopAllClicked?.Invoke(); };
        var half = (PanelWidth - 2 * Pad - 8) / 2;
        start.SetBounds(Pad, y, half, 32);
        stop.SetBounds(Pad + half + 8, y, half, 32);
        Track(start); Track(stop);
        y += 32 + 10;

        y = Add(new Divider(), y);
        var auto  = new SwitchRow("Start with Windows", StartWithWindows);
        var tray  = new SwitchRow("Keep running in the tray when closed", CloseToTray);
        auto.Toggled += on => { StartWithWindows = on; StartWithWindowsChanged?.Invoke(on); };
        tray.Toggled += on => { CloseToTray = on; CloseToTrayChanged?.Invoke(on); };
        y = Add(auto, y);
        y = Add(tray, y);

        y = Add(new Divider(), y);
        var open = new ActionRow("Open Trion", bold: true);
        var exit = new ActionRow("Exit", bold: false);
        open.Click += (_, _) => { Hide(); OpenClicked?.Invoke(); };
        exit.Click += (_, _) => { Hide(); ExitClicked?.Invoke(); };
        y = Add(open, y);
        y = Add(exit, y);

        Height = y + Pad - 4;
        ResumeLayout();
        Invalidate();
    }

    private int Add(Control c, int y)
    {
        c.SetBounds(Pad - 6, y, PanelWidth - 2 * (Pad - 6), c.Height);
        Track(c);
        return y + c.Height;
    }

    private void Track(Control c)
    {
        _content.Add(c);
        Controls.Add(c);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(TrionStyle.Mix(TrionStyle.Surface, TrionStyle.Accent, 0.35));
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    // -- The parts -----------------------------------------------------------------------

    private abstract class Part : Control
    {
        protected bool Hover;

        protected Part(int height)
        {
            Height = height;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected virtual bool Interactive => false;

        protected override void OnMouseEnter(EventArgs e) { if (Interactive && Enabled) { Hover = true; Cursor = Cursors.Hand; Invalidate(); } base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode     = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var bg = new SolidBrush(TrionStyle.Surface);
            e.Graphics.FillRectangle(bg, ClientRectangle);
            if (Hover)
            {
                using var path = Rounded(new Rectangle(0, 1, Width - 1, Height - 3), 6);
                using var fill = new SolidBrush(TrionStyle.Mix(TrionStyle.Surface, TrionStyle.Accent, 0.14));
                e.Graphics.FillPath(fill, path);
            }
            Draw(e.Graphics);
        }

        protected abstract void Draw(Graphics g);

        protected void Text_(Graphics g, string text, Font font, Color color, Rectangle r, TextFormatFlags align = TextFormatFlags.Left) =>
            TextRenderer.DrawText(g, text, font, r, color, align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private sealed class Header(string? summary) : Part(summary is null ? 34 : 52)
    {
        private static readonly Font Brand = new("Segoe UI Semibold", 13f);
        private static readonly Font Sub   = new("Segoe UI", 9.5f);
        private static readonly Font Small = new("Segoe UI", 8.5f);

        protected override void Draw(Graphics g)
        {
            // Measured and drawn with the same (default) padding, so the name is never cut
            var w = TextRenderer.MeasureText(g, "TRION", Brand).Width;
            Text_(g, "TRION", Brand, TrionStyle.Accent, new Rectangle(2, 0, w, 30));
            Text_(g, "Control Panel", Sub, TrionStyle.TextMuted, new Rectangle(2 + w, 2, Width - w - 4, 30));
            if (summary is not null) Text_(g, summary, Small, TrionStyle.TextMuted, new Rectangle(6, 28, Width - 12, 20));
        }
    }

    private sealed class Divider() : Part(13)
    {
        protected override void Draw(Graphics g)
        {
            using var p = new Pen(TrionStyle.Border);
            g.DrawLine(p, 6, Height / 2, Width - 6, Height / 2);
        }
    }

    private sealed class Caption(string text) : Part(24)
    {
        private static readonly Font F = new("Segoe UI Semibold", 7.5f);
        protected override void Draw(Graphics g) => Text_(g, text, F, TrionStyle.TextMuted, new Rectangle(6, 0, Width - 12, Height));
    }

    // A service or server: Trion's state dot, its name, its state on the right
    private sealed class StatusLine(StatusRow row) : Part(28)
    {
        private static readonly Font F = new("Segoe UI", 9.5f);

        protected override void Draw(Graphics g)
        {
            using var dot = new SolidBrush(StateColor(row.State));
            g.FillEllipse(dot, 8, Height / 2 - 4, 8, 8);
            var right = TextRenderer.MeasureText(g, row.Text, F).Width;
            Text_(g, row.Name, F, TrionStyle.Text, new Rectangle(24, 0, Width - 30 - right, Height));
            Text_(g, row.Text, F, TrionStyle.TextMuted, new Rectangle(Width - right - 6, 0, right, Height), TextFormatFlags.Right);
        }
    }

    private sealed class ActionRow(string text, bool bold) : Part(34)
    {
        private static readonly Font Normal = new("Segoe UI", 9.5f);
        private static readonly Font Bold   = new("Segoe UI Semibold", 9.5f);
        protected override bool Interactive => true;
        protected override void Draw(Graphics g) => Text_(g, text, bold ? Bold : Normal, Hover ? TrionStyle.Text : TrionStyle.Mix(TrionStyle.Text, TrionStyle.Surface, 0.1), new Rectangle(10, 0, Width - 20, Height));
    }

    // A setting with a switch drawn like MudBlazor's: a pill, the accent when on
    private sealed class SwitchRow(string text, bool on) : Part(34)
    {
        private static readonly Font F = new("Segoe UI", 9.5f);
        private bool _on = on;
        public event Action<bool>? Toggled;
        protected override bool Interactive => true;

        protected override void OnClick(EventArgs e)
        {
            _on = !_on;
            Invalidate();
            Toggled?.Invoke(_on);
            base.OnClick(e);
        }

        protected override void Draw(Graphics g)
        {
            Text_(g, text, F, TrionStyle.Text, new Rectangle(10, 0, Width - 64, Height));
            var track = new Rectangle(Width - 46, Height / 2 - 8, 34, 16);
            using var path = Rounded(track, 8);
            using var fill = new SolidBrush(_on ? TrionStyle.Mix(TrionStyle.Surface, TrionStyle.Accent, 0.55) : TrionStyle.Mix(TrionStyle.Surface, TrionStyle.Text, 0.15));
            g.FillPath(fill, path);
            var knob = _on ? new Rectangle(track.Right - 14, track.Top + 2, 12, 12) : new Rectangle(track.Left + 2, track.Top + 2, 12, 12);
            using var k = new SolidBrush(_on ? TrionStyle.Accent : TrionStyle.TextMuted);
            g.FillEllipse(k, knob);
        }
    }

    // Start all / Stop all, as Trion's buttons: filled in the accent, or outlined
    private sealed class PillButton(string text, bool primary) : Part(32)
    {
        private static readonly Font F = new("Segoe UI Semibold", 9.5f);
        protected override bool Interactive => true;

        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new SolidBrush(TrionStyle.Surface)) g.FillRectangle(bg, ClientRectangle);
            using var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 8);
            var accent = Enabled ? TrionStyle.Accent : TrionStyle.Mix(TrionStyle.Surface, TrionStyle.TextMuted, 0.5);
            if (primary)
            {
                using var fill = new SolidBrush(Hover ? TrionStyle.Mix(accent, Color.White, 0.15) : accent);
                g.FillPath(fill, path);
                Text_(g, text, F, Enabled ? TrionStyle.Panel : TrionStyle.Surface, ClientRectangle, TextFormatFlags.HorizontalCenter);
            }
            else
            {
                if (Hover)
                {
                    using var fill = new SolidBrush(TrionStyle.Mix(TrionStyle.Surface, accent, 0.14));
                    g.FillPath(fill, path);
                }
                using var pen = new Pen(accent);
                g.DrawPath(pen, path);
                Text_(g, text, F, Enabled ? TrionStyle.Text : TrionStyle.TextMuted, ClientRectangle, TextFormatFlags.HorizontalCenter);
            }
        }

        protected override void Draw(Graphics g) { }
    }

    // -- Helpers ---------------------------------------------------------------------------

    // Trion's state colours (TrionThemes.cs): green running, red crashed, amber busy, blue info, grey stopped
    public static Color StateColor(string state) => state switch
    {
        "Up"   => Color.FromArgb(0x2E, 0xE6, 0xA6),
        "Down" => Color.FromArgb(0xFF, 0x5C, 0x7A),
        "Busy" => Color.FromArgb(0xFF, 0xC8, 0x57),
        "Info" => Color.FromArgb(0x8B, 0x93, 0xFF),
        _      => Color.FromArgb(0x60, 0x60, 0x80),
    };

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
