using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Trion.Web.Window;

/// <summary>
/// Trion's look for the parts of the window Windows draws: the title bar (DWM: dark mode, and on Windows 11 the
/// caption, text and border colours), and the colours of Trion's own frame and tray panel. The colours start as
/// Trion's dark palette (TrionThemes.cs) and follow the page: wwwroot/js/trion-window.js sends the theme's
/// colours (light/dark, accent) whenever they change, and the last ones are kept for the next start.
/// </summary>
internal static class TrionStyle
{
    public static bool  Dark       { get; private set; } = true;
    public static Color Background { get; private set; } = Color.FromArgb(0x13, 0x13, 0x1F);   // page
    public static Color Surface    { get; private set; } = Color.FromArgb(0x1A, 0x1A, 0x28);   // cards, the menu
    public static Color Panel      { get; private set; } = Color.FromArgb(0x0F, 0x0F, 0x1A);   // side panel, header, title bar
    public static Color Text       { get; private set; } = Color.FromArgb(0xE4, 0xE4, 0xF0);
    public static Color TextMuted  { get; private set; } = Color.FromArgb(0x88, 0x88, 0xA8);
    public static Color Accent     { get; private set; } = Color.FromArgb(0x00, 0xD4, 0xFF);

    public static Color Border => Mix(Surface, Text, 0.12);

    /// <summary>Raised after the page sent other colours.</summary>
    public static event Action? Changed;

    /// <summary>The page's theme (CSS colours: #rrggbb or rgb()/rgba()); unreadable values keep the current ones.</summary>
    public static void Apply(bool dark, string? background, string? surface, string? panel, string? text, string? muted, string? accent)
    {
        Dark       = dark;
        Background = Parse(background) ?? Background;
        Surface    = Parse(surface)    ?? Surface;
        Panel      = Parse(panel)      ?? Panel;
        Text       = Parse(text)       ?? Text;
        TextMuted  = Parse(muted)      ?? TextMuted;
        Accent     = Parse(accent)     ?? Accent;
        Changed?.Invoke();
    }

    /// <summary>The colours as saved in the window's preferences (#rrggbb each).</summary>
    public static string[] Save() => [Dark ? "dark" : "light", Hex(Background), Hex(Surface), Hex(Panel), Hex(Text), Hex(TextMuted), Hex(Accent)];

    public static void Load(string[]? saved)
    {
        if (saved is not { Length: 7 }) return;
        Apply(saved[0] != "light", saved[1], saved[2], saved[3], saved[4], saved[5], saved[6]);
    }

    // -- The title bar ---------------------------------------------------------------------

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int UseImmersiveDarkModeOld = 19, UseImmersiveDarkMode = 20;
    private const int WindowCornerPreference  = 33, BorderColor = 34, CaptionColor = 35, TextColor = 36;

    /// <summary>Dark (or light) title bar; on Windows 11 also Trion's panel colour, text and an accent border.</summary>
    public static void StyleTitleBar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var dark = Dark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkModeOld, ref dark, sizeof(int));   // Windows 10 before 20H1
        var caption = ColorRef(Panel);
        var text    = ColorRef(Text);
        var border  = ColorRef(Mix(Panel, Accent, 0.55));
        DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(int));   // Windows 11; ignored before
        DwmSetWindowAttribute(hwnd, TextColor,    ref text,    sizeof(int));
        DwmSetWindowAttribute(hwnd, BorderColor,  ref border,  sizeof(int));
    }

    /// <summary>Rounded corners (Windows 11), for the tray panel.</summary>
    public static void RoundCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var round = 3;   // DWMWCP_ROUNDSMALL
        DwmSetWindowAttribute(hwnd, WindowCornerPreference, ref round, sizeof(int));
    }

    // -- Helpers ---------------------------------------------------------------------------

    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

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

    /// <summary>#rgb, #rrggbb, rgb(r,g,b) or rgba(r,g,b,a); null when it is none of them.</summary>
    public static Color? Parse(string? css)
    {
        if (string.IsNullOrWhiteSpace(css)) return null;
        css = css.Trim();
        try
        {
            if (css.StartsWith('#'))
            {
                var h = css[1..];
                if (h.Length == 3) h = string.Concat(h.Select(c => $"{c}{c}"));
                if (h.Length is 6 or 8)
                    return Color.FromArgb(int.Parse(h[..2], NumberStyles.HexNumber), int.Parse(h[2..4], NumberStyles.HexNumber), int.Parse(h[4..6], NumberStyles.HexNumber));
                return null;
            }
            var open = css.IndexOf('(');
            if (open < 0 || !css.EndsWith(')')) return null;
            var parts = css[(open + 1)..^1].Split([',', ' ', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return null;
            int Channel(string s) => (int)Math.Clamp(double.Parse(s.TrimEnd('%'), CultureInfo.InvariantCulture), 0, 255);
            return Color.FromArgb(Channel(parts[0]), Channel(parts[1]), Channel(parts[2]));
        }
        catch (FormatException) { return null; }
        catch (OverflowException) { return null; }
    }
}
