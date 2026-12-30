using MudBlazor;

namespace Trion.Plugins.Sdk.Components;

/// <summary>
/// Trion's own icons: one drawn for each thing Trion has (its pages, settings, servers) and one per WoW expansion
/// for the repacks, all in one style (a 1.6 line with a soft tint, 24 x 24). They are icon strings like
/// MudBlazor's, so they go wherever an <c>Icon</c> goes (MudIcon, MudButton, PluginNavItem, RailPages...).
/// Small actions on buttons (Save, Delete, Refresh) stay MudBlazor's Material icons.
/// <para>Modules written before the set existed pass Material icons: where one of those stands for something Trion
/// has an icon for, the side panel, the rail, the bottom bar and the SDK's components draw Trion's instead
/// (<see cref="Resolve"/>). The drawings are original: no game art.</para>
/// </summary>
public static class TrionIcons
{
    /// <summary>A gauge.</summary>
    public const string Dashboard =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 13a8 8 0 0 1 16 0v4a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 17v-4a8 8 0 0 1 16 0v4a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z\"/><path d=\"M12 14l3.5-4.5\"/><circle cx=\"12\" cy=\"14\" r=\"1.3\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M7 13a5 5 0 0 1 2-4M12 5v1.5\"/></g>";

    /// <summary>A crate: the repack catalog.</summary>
    public const string Repacks =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 8l8-4 8 4v8l-8 4-8-4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 8l8-4 8 4v8l-8 4-8-4z\"/><path d=\"M4 8l8 4 8-4M12 12v8\"/><path d=\"M8 6l8 4\"/></g>";

    /// <summary>An anvil: build a server yourself.</summary>
    public const string RepackBuilder =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M5 11h11a3 3 0 0 0 3-3H5z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M5 8h14a3 3 0 0 1-3 3h-1.5l1 4H8.5l1-4H5z\"/><path d=\"M6.5 18.5h11M8.5 15l-1 3.5M15.5 15l1 3.5\"/><path d=\"M5 8L2.5 8.5 5 10\"/></g>";

    /// <summary>A database with a pen.</summary>
    public const string DatabaseEditor =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 6c0-1.7 3.1-3 7-3s7 1.3 7 3v4c0 1.7-3.1 3-7 3s-7-1.3-7-3z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M18 6c0 1.7-3.1 3-7 3S4 7.700 4 6s3.100-3 7-3 7 1.300 7 3z\"/><path d=\"M4 6v12c0 1.5 2.500 2.700 6 3M4 12c0 1.500 2.500 2.700 6 3M18 6v4\"/><path d=\"M14 20.500l.6-2.6 4.900-4.900a1.400 1.400 0 0 1 2 2L16.600 20z\"/></g>";

    /// <summary>A globe: addresses, the website.</summary>
    public const string Ddns =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M3 12h18M12 3c2.500 2.600 3.800 5.600 3.800 9s-1.300 6.400-3.800 9M12 3C9.500 5.600 8.200 8.600 8.200 12s1.300 6.400 3.800 9\"/></g>";

    /// <summary>A scroll.</summary>
    public const string EventLog =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M7 4h11v13a3 3 0 0 1-3 3H7z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M7 17V6a2 2 0 0 0-2-2 2 2 0 0 0-2 2v2h4\"/><path d=\"M5 4h11a2 2 0 0 1 2 2v11.500a2.500 2.500 0 0 1-5 0V16H7v1.500A2.500 2.500 0 0 0 9.500 20h6\"/><path d=\"M10 8.500h5M10 12h5\"/></g>";

    /// <summary>A shield with a ban sign.</summary>
    public const string Fail2ban =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3l7 2.500v5.500c0 4.500-3 8-7 10-4-2-7-5.500-7-10V5.500z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 3l7 2.500v5.500c0 4.500-3 8-7 10-4-2-7-5.500-7-10V5.500z\"/><circle cx=\"12\" cy=\"11.5\" r=\"3.2\"/><path d=\"M9.800 13.700l4.400-4.400\"/></g>";

    /// <summary>A wall.</summary>
    public const string Firewall =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M3 5h18v14H3z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M3 5h18v14H3zM3 9.700h18M3 14.300h18M9 5v4.700M15 5v4.700M12 9.700v4.600M6 9.700v4.600M18 9.700v4.600M9 14.300V19M15 14.300V19\"/></g>";

    /// <summary>A newspaper.</summary>
    public const string News =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 5h13v14H6a2 2 0 0 1-2-2z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M17 9h3v8a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V5h13v12a2 2 0 0 0 2 2\"/><path d=\"M7 8.500h7v3.500H7zM7 15.500h7\"/></g>";

    /// <summary>A shining heart.</summary>
    public const string Supporters =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 20s-7-4.300-7-9.500A3.800 3.800 0 0 1 12 8a3.800 3.800 0 0 1 7 2.500C19 15.700 12 20 12 20z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 20s-7-4.300-7-9.500A3.800 3.800 0 0 1 12 8a3.800 3.800 0 0 1 7 2.500C19 15.700 12 20 12 20z\"/><path d=\"M12 3v2M7 4l1 1.700M17 4l-1 1.700\"/></g>";

    /// <summary>A puzzle piece.</summary>
    public const string Modules =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 9h4.500a2 2 0 1 1 4 0H17v4.500a2 2 0 1 1 0 4V20H4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 9h4.500V8.500a2 2 0 1 1 4 0V9H17v4h.500a2 2 0 1 1 0 4H17v3H4z\"/></g>";

    /// <summary>A cog.</summary>
    public const string Settings =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 8.500a3.500 3.500 0 1 0 0 7 3.500 3.500 0 0 0 0-7z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"12\" cy=\"12\" r=\"3.2\"/><path d=\"M12 3l1.200 2.300 2.500-.700 .700 2.500 2.500.700-.700 2.500L20.500 12l-2.300 1.200.700 2.500-2.500.700-.700 2.500-2.500-.700L12 20.500l-1.200-2.300-2.500.700-.700-2.500-2.500-.700.700-2.500L3.500 12l2.300-1.200-.700-2.500 2.500-.700.700-2.500 2.500.700z\"/></g>";

    /// <summary>An arrow up in a turning ring.</summary>
    public const string Updates =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M19.500 9A8 8 0 1 0 20 12\"/><path d=\"M20 4.500V9h-4.500\"/><path d=\"M12 16V9M9 11.500l3-3 3 3\"/></g>";

    /// <summary>A bell.</summary>
    public const string Notifications =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M6 16v-5a6 6 0 0 1 12 0v5l1.500 2h-15z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M6 16v-5a6 6 0 0 1 12 0v5l1.500 2h-15z\"/><path d=\"M10 20.500a2.200 2.200 0 0 0 4 0M12 3v2\"/></g>";

    /// <summary>A palette.</summary>
    public const string Appearance =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3a9 9 0 0 0 0 18c1.400 0 2-1 2-2 0-1.400-1-1.600-1-3 0-1.200 1-2 2.200-2H17a4 4 0 0 0 4-4c0-4-4-7-9-7z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 3a9 9 0 0 0 0 18c1.400 0 2-1 2-2 0-1.400-1-1.600-1-3 0-1.200 1-2 2.200-2H17a4 4 0 0 0 4-4c0-4-4-7-9-7z\"/><circle cx=\"7.5\" cy=\"11\" r=\"1.1\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"10.5\" cy=\"7.2\" r=\"1.1\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"15\" cy=\"7.5\" r=\"1.1\" fill=\"currentColor\" stroke=\"none\"/></g>";

    /// <summary>A database.</summary>
    public const string Database =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M5 6c0-1.700 3.100-3 7-3s7 1.300 7 3v4c0 1.700-3.100 3-7 3s-7-1.300-7-3z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M19 6c0 1.700-3.100 3-7 3S5 7.700 5 6s3.100-3 7-3 7 1.300 7 3z\"/><path d=\"M5 6v12c0 1.700 3.100 3 7 3s7-1.300 7-3V6M5 12c0 1.700 3.100 3 7 3s7-1.300 7-3\"/></g>";

    /// <summary>Two servers.</summary>
    public const string GameServers =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 4h16v7H4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 4h16v7H4zM4 13h16v7H4z\"/><circle cx=\"7.5\" cy=\"7.5\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"7.5\" cy=\"16.5\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M11 7.500h5.500M11 16.500h5.500\"/></g>";

    /// <summary>A server with a wrench.</summary>
    public const string CustomServers =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 4h16v6H4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 4h16v6H4zM12 13H4v6h7\"/><circle cx=\"7.5\" cy=\"7\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"7.5\" cy=\"16\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M20.500 13.500a3 3 0 0 1-3.900 3.400L14 19.500a1.300 1.300 0 0 1-1.900-1.900l2.600-2.600a3 3 0 0 1 3.400-3.900L16.500 12.800l.700 1.600 1.600.700z\"/></g>";

    /// <summary>An arrow into a tray.</summary>
    public const string Installation =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 14h16v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 14v5a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-5\"/><path d=\"M12 3v11M7.500 10l4.500 4.500L16.500 10\"/></g>";

    /// <summary>Sliders.</summary>
    public const string Configuration =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M3.500 5h17v3h-17zM3.500 16h17v3h-17z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 6.500h9M17 6.500h3M4 12h3M11 12h9M4 17.500h9M17 17.500h3\"/><circle cx=\"15\" cy=\"6.5\" r=\"2\"/><circle cx=\"9\" cy=\"12\" r=\"2\"/><circle cx=\"15\" cy=\"17.5\" r=\"2\"/></g>";

    /// <summary>A rosette with a tick.</summary>
    public const string Certificates =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3a6 6 0 1 0 0 12 6 6 0 0 0 0-12z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"12\" cy=\"9\" r=\"6\"/><path d=\"M9.500 9l1.800 1.800L14.800 7.300\"/><path d=\"M8.500 14v7l3.500-2 3.500 2v-7\"/></g>";

    /// <summary>People.</summary>
    public const string Community =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M3 20a6 6 0 0 1 12 0z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"9\" cy=\"8.5\" r=\"3.5\"/><path d=\"M3 20a6 6 0 0 1 12 0\"/><path d=\"M15.500 5.300a3.500 3.500 0 0 1 0 6.400M17.500 14.600A6 6 0 0 1 21 20\"/></g>";

    /// <summary>A shop: the module store.</summary>
    public const string Browse =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 10h16v10H4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M3 9l1.500-5h15L21 9a3 3 0 0 1-6 0 3 3 0 0 1-6 0 3 3 0 0 1-6 0z\"/><path d=\"M4.500 12v8h15v-8M9.500 20v-4.500h5V20\"/></g>";

    /// <summary>A game pad.</summary>
    public const string GameClient =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M7 8h10a5 5 0 0 1 5 5v2a3 3 0 0 1-5.500 1.700L15.500 15h-7l-1 1.700A3 3 0 0 1 2 15v-2a5 5 0 0 1 5-5z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M7 8h10a5 5 0 0 1 5 5v2a3 3 0 0 1-5.500 1.700L15.500 15h-7l-1 1.700A3 3 0 0 1 2 15v-2a5 5 0 0 1 5-5z\"/><path d=\"M7.500 10.200v3M6 11.700h3\"/><circle cx=\"15.5\" cy=\"12.6\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"18\" cy=\"10.8\" r=\"0.9\" fill=\"currentColor\" stroke=\"none\"/></g>";

    /// <summary>A browser window.</summary>
    public const string Web =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M3 5h18v14H3z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M3 5h18v14H3zM3 9h18\"/><circle cx=\"5.7\" cy=\"7\" r=\"0.6\" fill=\"currentColor\" stroke=\"none\"/><circle cx=\"8\" cy=\"7\" r=\"0.6\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M7 13h6M7 16h10\"/></g>";

    /// <summary>A key: the login server.</summary>
    public const string Logon =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M8 9a5 5 0 1 0 0 10 5 5 0 0 0 0-10z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"8\" cy=\"14\" r=\"5\"/><circle cx=\"8\" cy=\"14\" r=\"1.3\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M12 10.500L20.500 3M17 6.500l2.500 2.500M14.500 8.500l2 2\"/></g>";

    /// <summary>A planet: the world server.</summary>
    public const string World =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"12\" cy=\"12\" r=\"7\"/><path d=\"M6.500 8.500c2 .500 3 1.500 3 3s-1.500 2-1.500 3.500 1 2.500 2 3.500M17.500 7.500c-1.500.500-2.500 1.500-2.500 2.500s1 1.500 2.500 1.500 1.500 1 1.500 2\"/><path d=\"M2.500 15.500c-.800 1.300-.900 2.300-.300 2.900 1.500 1.500 7-1 12.200-5.600 5.200-4.600 8.300-9.600 6.800-11.100-.600-.600-1.700-.500-3 .100\"/></g>";

    /// <summary>Classic: a shield with a sword.</summary>
    public const string Classic =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3l7 2.500v6c0 4.500-3 7.500-7 9.500-4-2-7-5-7-9.500v-6z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 3l7 2.500v6c0 4.500-3 7.500-7 9.500-4-2-7-5-7-9.500v-6z\"/><path d=\"M12 7v8M9.500 9.500h5M10.500 15h3\"/></g>";

    /// <summary>The Burning Crusade: a gate.</summary>
    public const string Tbc =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M7 21V10a5 5 0 0 1 10 0v11z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 21V10a8 8 0 0 1 16 0v11M7 21V10a5 5 0 0 1 10 0v11M3 21h18\"/><path d=\"M12 10.500c1.800 0 2.500 1.500 2.500 3s-1 3-2.500 3-2.500-1.200-2.500-2.500 1-2 2-2 1.300.600 1.300 1.300\"/></g>";

    /// <summary>Wrath of the Lich King: a helm with a crown of spikes.</summary>
    public const string Wotlk =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M6.500 10.500L5 3.500l3.500 3 1.500-4 2 3.500 2-3.500 1.500 4 3.500-3-1.500 7V17l-3 4h-5l-3-4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M6.500 10.500L5 3.500l3.500 3 1.500-4 2 3.500 2-3.500 1.500 4 3.500-3-1.500 7V17l-3 4h-5l-3-4z\"/><path d=\"M8.500 12.500l2.500 1v2M15.500 12.500l-2.500 1v2M12 10v11\"/></g>";

    /// <summary>Cataclysm: a flame.</summary>
    public const string Cata =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 21c-4 0-7-2.800-7-6.800 0-3 2-5 3.500-7 .300 2 1.200 3 2.200 3.500C10.200 7.500 11.500 4.500 14 3c-.300 2.500 1 4.200 2.500 6 1.300 1.500 2.500 3.200 2.500 5.500 0 3.800-3 6.500-7 6.500z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 21c-4 0-7-2.800-7-6.800 0-3 2-5 3.500-7 .300 2 1.200 3 2.200 3.500C10.200 7.500 11.500 4.500 14 3c-.300 2.500 1 4.200 2.500 6 1.300 1.500 2.500 3.200 2.500 5.500 0 3.800-3 6.500-7 6.500z\"/><path d=\"M12 21c-1.800 0-3-1.300-3-3 0-1.800 1.500-2.800 3-5 1.500 2.200 3 3.200 3 5 0 1.700-1.200 3-3 3z\"/></g>";

    /// <summary>Mists of Pandaria: a temple.</summary>
    public const string Mop =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M5 20h14v-7H5z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M2.500 13h19M4.500 13c2.500-1 4-3 4.500-6h6c.500 3 2 5 4.500 6M9 7c1-1 2-2.500 3-4 1 1.500 2 3 3 4\"/><path d=\"M6 13v7M18 13v7M4 20h16M10.500 20v-3.500h3V20\"/></g>";

    /// <summary>Warlords of Draenor: an axe.</summary>
    public const string Wod =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12.500 6.500c2.500-3 6-3.500 8.500-1.500-.500 4-3 7-7 8z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M5 20.500L16.500 4M12.500 6.500c2.500-3 6-3.500 8.500-1.500-.500 4-3 7-7 8M12.500 6.500l1.500 6.500M4 19l2.500 2\"/></g>";

    /// <summary>Legion: an eye.</summary>
    public const string Legion =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M3 12s3.500-6 9-6 9 6 9 6-3.500 6-9 6-9-6-9-6z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M3 12s3.500-6 9-6 9 6 9 6-3.500 6-9 6-9-6-9-6z\"/><path d=\"M12 8.500c.800 1.200.800 5.800 0 7M12 8.500c-.800 1.200-.800 5.800 0 7\"/><path d=\"M5 5.500l2 1.700M19 5.500l-2 1.700M12 2.500v2\"/></g>";

    /// <summary>Battle for Azeroth: an anchor.</summary>
    public const string Bfa =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M5 13a7 7 0 0 0 14 0z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><circle cx=\"12\" cy=\"5\" r=\"2\"/><path d=\"M12 7v14M8 10.500h8M4.500 13a7.500 7.500 0 0 0 15 0M3 14l1.500-1.500L6 14M18 14l1.500-1.500L21 14\"/></g>";

    /// <summary>Shadowlands: a broken ring.</summary>
    public const string Sl =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M14.500 3.400A9 9 0 0 1 20.600 9.500M21 12.800A9 9 0 0 1 9.500 20.600M5.600 18.400A9 9 0 0 1 9.500 3.400\"/><path d=\"M12 7l3 5-3 5-3-5z\"/></g>";

    /// <summary>Dragonflight: a wing.</summary>
    public const string Df =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M4 19c1-7 5-12 16-14-1 4-3 6-6 7 2 0 3 .500 4 1-2 3-5 4.500-8 4.500 .500 1 1.500 1.500 2.500 1.500H4z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M4 19c1-7 5-12 16-14-1 4-3 6-6 7 2 0 3 .500 4 1-2 3-5 4.500-8 4.500\"/><path d=\"M4 19c3-4 6-7 10-9M4 19h8.500\"/></g>";

    /// <summary>The War Within: a crystal.</summary>
    public const string Tww =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3l6 6-6 12-6-12z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 3l6 6-6 12-6-12zM6 9h12M12 3l-2.500 6 2.500 12 2.500-12z\"/></g>";

    /// <summary>A flame: the Legend supporters.</summary>
    public const string TierLegend = Cata;

    /// <summary>A crown: the Champion supporters.</summary>
    public const string TierChampion =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M5.500 16L4 7l3.500 3.500L9.500 3.500 12 9l2.500-5.500 2 7L20 7l-1.500 9z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M5.500 16L4 7l3.500 3.500L9.500 3.500 12 9l2.500-5.500 2 7L20 7l-1.500 9z\"/><path d=\"M5.500 16h13v3.500h-13zM12 12.500l1.200 1.700-1.200 1.800-1.200-1.800z\"/></g>";

    /// <summary>A shield: the Guardian supporters.</summary>
    public const string TierGuardian =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M12 3l7 2.500v5.500c0 4.500-3 8-7 10-4-2-7-5.500-7-10V5.500z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M12 3l7 2.500v5.500c0 4.500-3 8-7 10-4-2-7-5.500-7-10V5.500z\"/><path d=\"M9 11.500l2.200 2.200L15.200 9.500\"/></g>";

    /// <summary>A feather: the Support supporters.</summary>
    public const string TierSupport =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"M20 4c-7 0-12 3.500-13 10l-.500 3 3-.500c6.500-1 10.500-5.500 10.500-12.500z\" fill=\"currentColor\" stroke=\"none\" opacity=\".22\"/><path d=\"M20 4c-7 0-12 3.500-13 10l-.500 3 3-.500c6.500-1 10.500-5.500 10.500-12.500z\"/><path d=\"M4 20L15 9M9.500 14.500h4M11.500 12.500V9\"/></g>";

    /// <summary>The icon of a WoW expansion by its catalog name ("wotlk", "tbc"...); a planet for one Trion does not know.</summary>
    public static string Expansion(string? expansion) => expansion?.Trim().ToLowerInvariant() switch
    {
        "classic" or "vanilla" => Classic,
        "tbc"    => Tbc,
        "wotlk"  => Wotlk,
        "cata"   => Cata,
        "mop"    => Mop,
        "wod"    => Wod,
        "legion" => Legion,
        "bfa"    => Bfa,
        "sl"     => Sl,
        "df"     => Df,
        "tww"    => Tww,
        _        => World,
    };

    // Material icons that modules use for the things Trion has an icon of its own for
    private static readonly Dictionary<string, string> Replacements = new()
    {
        [Icons.Material.Filled.Dashboard]         = Dashboard,
        [Icons.Material.Filled.InstallDesktop]    = Repacks,
        [Icons.Material.Filled.Construction]      = RepackBuilder,
        [Icons.Material.Filled.Storage]           = Database,
        [Icons.Material.Filled.Language]          = Ddns,
        [Icons.Material.Filled.ReceiptLong]       = EventLog,
        [Icons.Material.Filled.GppGood]           = Fail2ban,
        [Icons.Material.Filled.Shield]            = Firewall,
        [Icons.Material.Filled.Newspaper]         = News,
        [Icons.Material.Filled.VolunteerActivism] = Supporters,
        [Icons.Material.Filled.Extension]         = Modules,
        [Icons.Material.Filled.Settings]          = Settings,
        [Icons.Material.Filled.SystemUpdate]      = Updates,
        [Icons.Material.Filled.Notifications]     = Notifications,
        [Icons.Material.Filled.Palette]           = Appearance,
        [Icons.Material.Filled.Dns]               = GameServers,
        [Icons.Material.Filled.Download]          = Installation,
        [Icons.Material.Filled.Tune]              = Configuration,
        [Icons.Material.Filled.VerifiedUser]      = Certificates,
        [Icons.Material.Filled.Groups]            = Community,
        [Icons.Material.Filled.Storefront]        = Browse,
        [Icons.Material.Filled.SportsEsports]     = GameClient,
        [Icons.Material.Filled.Public]            = World,
    };

    /// <summary>Trion's icon for what <paramref name="icon"/> stands for, when it has one; else the icon as it is.</summary>
    public static string Resolve(string? icon) =>
        icon is null ? "" : Replacements.GetValueOrDefault(icon, icon);
}
