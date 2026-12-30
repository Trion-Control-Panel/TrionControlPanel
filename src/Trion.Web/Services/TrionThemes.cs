using MudBlazor;

namespace Trion.Web.Services;

// -- Per-color accent (dark and light accent hex + contrast foreground) --------
// Each theme also has its own status colors, chosen to sit well next to its accent: they
// stay recognisable (green ok, amber warning, red error) but shift in hue, and never
// match the accent itself (Orange gets a yellow warning, Ocean a vermilion error). Info is
// also the second chart series, so it contrasts with the accent.

public sealed record TrionColorAccent(
    string Primary,       // Accent.Primary
    string Foreground,    // Text on an accent-colored button
    string Success,
    string Warning,
    string Error,
    string Info);

// -- One color entry -- only accent changes, base backgrounds are shared --------

public sealed record TrionColorEntry(
    string Id,
    string DisplayName,
    string AccentHex,     // Vivid swatch for the picker circle (dark accent)
    TrionColorAccent Dark,
    TrionColorAccent Light);

// -- Theme registry ------------------------------------------------------------

public static class TrionThemes
{
    public static readonly IReadOnlyList<TrionColorEntry> Colors =
    [
        new("TrionBlue", "Trion Blue", "#00D4FF",
            Dark:  new("#00D4FF", "#001E2E", Success: "#2EE6A6", Warning: "#FFC857", Error: "#FF5C7A", Info: "#8B93FF"),
            Light: new("#0097B5", "#FFFFFF", Success: "#0F8A66", Warning: "#B86E00", Error: "#C8264B", Info: "#4F5BD5")),

        new("Ocean", "Ocean", "#F43F5E",
            Dark:  new("#F43F5E", "#FFFFFF", Success: "#34D399", Warning: "#FACC15", Error: "#FF7A45", Info: "#A78BFA"),
            Light: new("#BE123C", "#FFFFFF", Success: "#047857", Warning: "#A16207", Error: "#C2410C", Info: "#6D28D9")),

        new("Green", "Green", "#4CAF50",
            Dark:  new("#4CAF50", "#FFFFFF", Success: "#9BE36D", Warning: "#FFB74D", Error: "#EF5350", Info: "#4DD0E1"),
            Light: new("#2E7D32", "#FFFFFF", Success: "#00897B", Warning: "#C25E00", Error: "#C62828", Info: "#00838F")),

        new("Orange", "Orange", "#FF9800",
            Dark:  new("#FF9800", "#16120E", Success: "#69D29A", Warning: "#FFE066", Error: "#FF5252", Info: "#4FC3F7"),
            Light: new("#E65100", "#FFFFFF", Success: "#2E7D32", Warning: "#9A7400", Error: "#C62828", Info: "#0277BD")),

        new("Lila", "Lila", "#AB47BC",
            Dark:  new("#AB47BC", "#FFFFFF", Success: "#66D9A8", Warning: "#FFB86C", Error: "#FF5C8A", Info: "#64B5F6"),
            Light: new("#7B1FA2", "#FFFFFF", Success: "#1E8E5A", Warning: "#B45309", Error: "#C2185B", Info: "#1565C0")),
    ];

    public static IReadOnlyList<TrionColorEntry> All  => Colors;
    public static TrionColorEntry Get(string id)      => Colors.FirstOrDefault(c => c.Id == id) ?? Colors[0];

    /// <summary>
    /// Builds a <see cref="MudTheme"/> with shared dark/light base palettes
    /// and the accent and status colors taken from the chosen color entry.
    /// </summary>
    public static MudTheme BuildMudTheme(string colorId)
    {
        var e = Get(colorId);
        return new MudTheme
        {
            PaletteDark      = MakeDark(e.Dark),
            PaletteLight     = MakeLight(e.Light),
            LayoutProperties = new LayoutProperties { DrawerWidthLeft = "220px" },
        };
    }

    // -- Shared dark base -- from DarkTheme.xaml --------------------------------
    // Background.Primary #13131F | .Secondary #1A1A28 | Sidebar #0F0F1A
    // Border.Default #282840
    // Foreground.Primary #E4E4F0 | .Secondary #8888A8 | .Muted #505070

    private static PaletteDark MakeDark(TrionColorAccent a) => new()
    {
        Primary                  = a.Primary,
        PrimaryContrastText      = a.Foreground,
        Secondary                = a.Primary,
        Background               = "#13131F",
        Surface                  = "#1A1A28",
        BackgroundGray           = "#0F0F1A",
        DrawerBackground         = "#0F0F1A",
        AppbarBackground         = "#0F0F1A",
        DrawerText               = "#8888A8",
        DrawerIcon               = "#8888A8",
        AppbarText               = "#E4E4F0",
        TextPrimary              = "#E4E4F0",
        TextSecondary            = "#8888A8",
        TextDisabled             = "#505070",
        ActionDefault            = "#8888A8",
        ActionDisabled           = "#505070",
        ActionDisabledBackground = "#50507033",
        Divider                  = "#282840",
        DividerLight             = "#282840",
        LinesDefault             = "#282840",
        TableLines               = "#282840",
        GrayDefault              = "#505070",
        GrayLight                = "#1A1A28",
        GrayLighter              = "#13131F",
        Dark                     = "#0F0F1A",
        Success                  = a.Success,
        Warning                  = a.Warning,
        Error                    = a.Error,
        Info                     = a.Info,
        // The dark variants' status colors are bright: dark text on them reads better
        SuccessContrastText      = "#13131F",
        WarningContrastText      = "#13131F",
        ErrorContrastText        = "#13131F",
        InfoContrastText         = "#13131F",
    };

    // -- Shared light base -- neutral light (all color light XAMLs share this) --
    // Background.Primary #F5F5F5 | .Secondary #FFFFFF | Sidebar #EBEBEB
    // Border.Default #E0E0E0
    // Foreground.Primary #1A1A1A | .Secondary #616161 | .Disabled #C0C0C0

    private static PaletteLight MakeLight(TrionColorAccent a) => new()
    {
        Primary                  = a.Primary,
        PrimaryContrastText      = a.Foreground,
        Secondary                = a.Primary,
        Background               = "#F5F5F5",
        Surface                  = "#FFFFFF",
        BackgroundGray           = "#EBEBEB",
        DrawerBackground         = "#EBEBEB",
        AppbarBackground         = "#EBEBEB",
        DrawerText               = "#616161",
        DrawerIcon               = "#616161",
        AppbarText               = "#1A1A1A",
        TextPrimary              = "#1A1A1A",
        TextSecondary            = "#616161",
        TextDisabled             = "#C0C0C0",
        ActionDefault            = "#616161",
        ActionDisabled           = "#C0C0C0",
        ActionDisabledBackground = "#C0C0C033",
        Divider                  = "#E0E0E0",
        DividerLight             = "#E0E0E0",
        LinesDefault             = "#E0E0E0",
        TableLines               = "#E0E0E0",
        GrayDefault              = "#C0C0C0",
        GrayLight                = "#FFFFFF",
        GrayLighter              = "#F5F5F5",
        Dark                     = "#EBEBEB",
        Success                  = a.Success,
        Warning                  = a.Warning,
        Error                    = a.Error,
        Info                     = a.Info,
        SuccessContrastText      = "#FFFFFF",
        WarningContrastText      = "#FFFFFF",
        ErrorContrastText        = "#FFFFFF",
        InfoContrastText         = "#FFFFFF",
    };
}
