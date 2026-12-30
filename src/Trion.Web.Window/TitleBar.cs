using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Trion.Web.Window;

/// <summary>
/// Trion's own title bar for the borderless window (<see cref="MainForm"/>): the Trion mark and name, the page's
/// title, and minimize / maximize / close drawn like Trion's header buttons. Dragging it moves the window through
/// Windows itself (so Aero Snap works), a double-click maximizes or restores.
/// </summary>
internal sealed class TitleBar : Control
{
    public const int BarHeight = 38;
    private const int ButtonWidth = 46;

    private enum Hit { None, Minimize, Maximize, Close }

    private readonly Form   _form;
    private readonly Icon?  _icon;   // 18 px, drawn left of the name
    private Hit _hover, _pressed;

    public TitleBar(Form form, Icon? icon)
    {
        _form  = form;
        _icon  = icon is null ? null : new Icon(icon, 18, 18);
        Dock   = DockStyle.Top;
        Height = BarHeight;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        form.TextChanged += (_, _) => Invalidate();
        form.Resize      += (_, _) => Invalidate();
        form.Activated   += (_, _) => Invalidate();
        form.Deactivate  += (_, _) => Invalidate();
    }

    // -- Drawing ------------------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode     = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var active = Form.ActiveForm == _form;

        using (var bg = new SolidBrush(TrionStyle.Panel)) g.FillRectangle(bg, ClientRectangle);
        using (var line = new Pen(TrionStyle.Border)) g.DrawLine(line, 0, Height - 1, Width, Height - 1);

        // The mark, TRION in the accent, then the page
        var x = 12;
        if (_icon is not null)
        {
            g.DrawIcon(_icon, new Rectangle(x, (Height - 18) / 2, 18, 18));
            x += 26;
        }
        using var brandFont = new Font("Segoe UI Semibold", 10f);
        using var textFont  = new Font("Segoe UI", 9.5f);
        var brand = Color.FromArgb(active ? 255 : 150, TrionStyle.Accent);
        x += DrawText(g, "TRION", brandFont, brand, x) + 6;
        x += DrawText(g, "Control Panel", textFont, TrionStyle.TextMuted, x) + 14;

        var title = PageTitle();
        if (title.Length > 0)
        {
            using var dot = new SolidBrush(TrionStyle.Mix(TrionStyle.Panel, TrionStyle.TextMuted, 0.6));
            g.FillEllipse(dot, x - 9, Height / 2 - 2, 4, 4);
            var room = Width - 3 * ButtonWidth - x - 12;
            if (room > 40)
                TextRenderer.DrawText(g, title, textFont, new Rectangle(x, 0, room, Height), active ? TrionStyle.Text : TrionStyle.TextMuted,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        DrawButton(g, Hit.Minimize);
        DrawButton(g, Hit.Maximize);
        DrawButton(g, Hit.Close);
    }

    // "Dashboard - Trion" -> "Dashboard": the brand is already on the left
    private string PageTitle()
    {
        var t = _form.Text ?? "";
        foreach (var suffix in new[] { " - Trion", " – Trion" })
            if (t.EndsWith(suffix, StringComparison.Ordinal)) t = t[..^suffix.Length];
        return t == "Trion Control Panel" ? "" : t;
    }

    private int DrawText(Graphics g, string text, Font font, Color color, int x)
    {
        var size = TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, text, font, new Point(x, (Height - size.Height) / 2), color, TextFormatFlags.NoPadding);
        return size.Width;
    }

    private void DrawButton(Graphics g, Hit which)
    {
        var r = ButtonRect(which);
        var hover = _hover == which;
        if (hover)
        {
            var bg = which == Hit.Close
                ? Color.FromArgb(0xFF, 0x5C, 0x7A)                                            // Trion's error red
                : TrionStyle.Mix(TrionStyle.Panel, TrionStyle.Text, _pressed == which ? 0.16 : 0.09);
            using var b = new SolidBrush(bg);
            g.FillRectangle(b, r);
        }
        var color = hover && which == Hit.Close ? Color.White : hover ? TrionStyle.Text : TrionStyle.TextMuted;
        using var p = new Pen(color, 1.2f);
        var cx = r.Left + r.Width / 2f;
        var cy = r.Top + r.Height / 2f;
        switch (which)
        {
            case Hit.Minimize:
                g.DrawLine(p, cx - 5, cy, cx + 5, cy);
                break;
            case Hit.Maximize when _form.WindowState == FormWindowState.Maximized:
                g.DrawRectangle(p, cx - 5, cy - 3, 8, 8);           // restore: two windows
                g.DrawLines(p, [new PointF(cx - 3, cy - 5), new PointF(cx + 5, cy - 5), new PointF(cx + 5, cy + 3)]);
                break;
            case Hit.Maximize:
                g.DrawRectangle(p, cx - 5, cy - 5, 10, 10);
                break;
            case Hit.Close:
                g.DrawLine(p, cx - 5, cy - 5, cx + 5, cy + 5);
                g.DrawLine(p, cx + 5, cy - 5, cx - 5, cy + 5);
                break;
        }
    }

    private Rectangle ButtonRect(Hit which) => which switch
    {
        Hit.Close    => new Rectangle(Width - ButtonWidth,     0, ButtonWidth, Height - 1),
        Hit.Maximize => new Rectangle(Width - 2 * ButtonWidth, 0, ButtonWidth, Height - 1),
        Hit.Minimize => new Rectangle(Width - 3 * ButtonWidth, 0, ButtonWidth, Height - 1),
        _            => Rectangle.Empty,
    };

    private Hit HitAt(Point p) =>
        ButtonRect(Hit.Close).Contains(p)    ? Hit.Close
      : ButtonRect(Hit.Maximize).Contains(p) ? Hit.Maximize
      : ButtonRect(Hit.Minimize).Contains(p) ? Hit.Minimize
      : Hit.None;

    // -- Mouse ---------------------------------------------------------------------------

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    private const int WM_NCLBUTTONDOWN = 0xA1, HTCAPTION = 2;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hit = HitAt(e.Location);
        if (hit != _hover) { _hover = hit; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = _pressed = Hit.None;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var hit = HitAt(e.Location);
        if (hit != Hit.None) { _pressed = hit; Invalidate(); return; }

        // The bar itself: let Windows move the window (snap, drag between screens, restore from maximized)
        if (e.Clicks == 2) { ToggleMaximize(); return; }
        ReleaseCapture();
        SendMessage(_form.Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var pressed = _pressed;
        _pressed = Hit.None;
        Invalidate();
        if (e.Button != MouseButtons.Left || pressed == Hit.None || HitAt(e.Location) != pressed) return;
        switch (pressed)
        {
            case Hit.Minimize: _form.WindowState = FormWindowState.Minimized; break;
            case Hit.Maximize: ToggleMaximize(); break;
            case Hit.Close:    _form.Close(); break;
        }
    }

    private void ToggleMaximize() =>
        _form.WindowState = _form.WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
}
