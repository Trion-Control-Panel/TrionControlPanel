using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Trion.Plugins.Sdk.Game;
using Trion.Plugins.Sdk.Localization;
using Trion.Plugins.Sdk.Phoenix;

namespace Trion.Plugin.WebServer.PublicSite;

/// <summary>
/// What every page of the players' website needs for its frame: title, menu, who is signed in, and the
/// visitor's language (<see cref="Lang"/>, from their browser: <see cref="GameWebsite.Language"/>). Every text
/// of the site goes through <see cref="T"/>.
/// </summary>
public sealed partial record SiteFrame(
    string  Title,
    string  Core,
    string  Expansion,
    string? User,
    bool    RegistrationOpen,
    bool    ShowPlayers,
    bool    ByEmail,
    string  CommunityUrl,
    string  Csrf,
    IReadOnlyList<SiteAdInfo> Ads,
    bool    AdsAllowed,
    bool    AskAds,
    string  Path = "/",
    string  Lang = "en")
{
    /// <summary>No ads at all: the pages that must never carry any (a notice while the realm's databases are away).</summary>
    public static readonly IReadOnlyList<SiteAdInfo> NoAds = [];

    /// <summary>The stylesheet's address changes with the module's version, so browsers fetch a new one after an update.</summary>
    public static readonly string AssetVersion = typeof(WebServerPlugin).Assembly.GetName().Version?.ToString() ?? "0";

    private static PluginTexts Texts => PluginTexts.For(typeof(WebServerPlugin).Assembly);

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();

    /// <summary>"wotlk", "classic"...: the page takes the expansion's colour from it. Letters only.</summary>
    public string ExpansionKey => new([.. (Expansion ?? "").Trim().ToLowerInvariant().Where(char.IsAsciiLetter).Take(12)]);

    /// <summary>
    /// What one place shows this visitor: banners always; an ad network's code only after they agreed, and until
    /// then the sentence Phoenix gave it as a stand-in, if any.
    /// A side shows one ad (a tall one, kept in view while the page scrolls), the bottom up to two.
    /// </summary>
    public IEnumerable<SiteAdInfo> AdsAt(string placement) =>
        Ads.Where(a => Place(a.Placement) == placement && (a.Kind == "banner" || AdsAllowed || a.Fallback is not null))
           .Take(placement == "bottom" ? 2 : 1);

    /// <summary>
    /// Where an ad goes on this site. The places were top, middle and bottom until 2026-11-28, when the ads moved to
    /// the sides: what an older Phoenix still sends as top goes left, middle goes right.
    /// </summary>
    private static string Place(string placement) => placement switch
    {
        "top"    => "left",
        "middle" => "right",
        _        => placement,
    };

    /// <summary>"Wrath of the Lich King" for "wotlk"; empty when the expansion is not known. A product name: the same in every language.</summary>
    public string ExpansionName => WowNames.Expansion(Expansion);

    /// <summary>A text of the site in the visitor's language. Written in English; Localization/*.json holds the others.</summary>
    public string T(string english, params object?[] args) => Texts.Get(Lang, english, args);

    /// <summary>
    /// A sentence with markup inside it (a link, a file name): the translated sentence is encoded, then
    /// <paramref name="parts"/> (HTML written by the page itself, never a visitor's value) take the places of {0}, {1}.
    /// </summary>
    public MarkupString Html(string english, params string[] parts)
    {
        try { return new(string.Format(CultureInfo.InvariantCulture, WebUtility.HtmlEncode(Texts.Get(Lang, english)), [.. parts])); }
        catch (FormatException) { return new(string.Format(CultureInfo.InvariantCulture, WebUtility.HtmlEncode(english), [.. parts])); }
    }

    /// <summary>
    /// A message that came back from the game's accounts (IGameAccounts, always English) in the visitor's
    /// language: looked up as it is, else with its numbers taken out ("... 16 characters ..." as "... {0} characters ...").
    /// A message without a translation stays English.
    /// </summary>
    public string Message(string english)
    {
        if (Lang == "en" || string.IsNullOrEmpty(english)) return english;
        var exact = Texts.Get(Lang, english);
        if (exact != english || english.Contains('{') || english.Contains('}')) return exact;

        var numbers  = new List<object?>();
        var template = Numbers().Replace(english, m => { numbers.Add(m.Value); return "{" + (numbers.Count - 1) + "}"; });
        if (numbers.Count == 0) return english;
        var translated = Texts.Get(Lang, template);
        if (translated == template) return english;
        try { return string.Format(CultureInfo.InvariantCulture, translated, [.. numbers]); }
        catch (FormatException) { return english; }
    }

    /// <summary>"4 March 2026" in the visitor's language.</summary>
    public string Date(DateTime date)
    {
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(Lang); }
        catch (CultureNotFoundException) { culture = CultureInfo.InvariantCulture; }
        return date.ToString("d MMMM yyyy", culture);
    }
}

/// <summary>The base of every page and piece of the players' website: the frame, and its texts through <see cref="T"/>.</summary>
public abstract class SitePage : ComponentBase
{
    [Parameter, EditorRequired] public SiteFrame Frame { get; set; } = default!;

    /// <inheritdoc cref="SiteFrame.T"/>
    protected string T(string english, params object?[] args) => Frame.T(english, args);

    /// <inheritdoc cref="SiteFrame.Html"/>
    protected MarkupString Html(string english, params string[] parts) => Frame.Html(english, parts);
}

public sealed record HomeModel(GameRealmSummary Realm, string Address, string Welcome, bool SetPortal, string ClientVersion);

public sealed record PlayersModel(bool RealmOnline, IReadOnlyList<GameCharacter> Online, IReadOnlyList<GameCharacter> Top);

public sealed record RegisterModel(string? Error, string Username, string Email, bool RequireEmail, int MaxPassword);

public sealed record LoginModel(string? Error, string Login);

public sealed record AccountModel(GameAccount Account, IReadOnlyList<GameCharacter> Characters, string? Message, bool MessageIsError, int MaxPassword);

/// <summary>
/// The game's names for the numbers its databases keep. Races and classes are English here and are shown
/// through <see cref="SiteFrame.T"/>; expansion names are product names and stay as they are.
/// </summary>
public static class WowNames
{
    public static string Expansion(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "classic" or "vanilla" => "Classic",
        "tbc"    => "The Burning Crusade",
        "wotlk"  => "Wrath of the Lich King",
        "cata"   => "Cataclysm",
        "mop"    => "Mists of Pandaria",
        "wod"    => "Warlords of Draenor",
        "legion" => "Legion",
        "bfa"    => "Battle for Azeroth",
        "sl"     => "Shadowlands",
        "df"     => "Dragonflight",
        "tww"    => "The War Within",
        _        => "",
    };

    /// <summary>The client version players need, where one version is the usual one for the expansion.</summary>
    public static string ClientVersion(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "classic" or "vanilla" => "1.12.1",
        "tbc"   => "2.4.3",
        "wotlk" => "3.3.5a",
        "cata"  => "4.3.4",
        "mop"   => "5.4.8",
        _       => "",
    };

    public static string Race(int id) => id switch
    {
        1 => "Human", 2 => "Orc", 3 => "Dwarf", 4 => "Night Elf", 5 => "Undead", 6 => "Tauren", 7 => "Gnome", 8 => "Troll",
        9 => "Goblin", 10 => "Blood Elf", 11 => "Draenei", 22 => "Worgen", 24 or 25 or 26 => "Pandaren", 27 => "Nightborne",
        28 => "Highmountain Tauren", 29 => "Void Elf", 30 => "Lightforged Draenei", 31 => "Zandalari Troll", 32 => "Kul Tiran",
        34 => "Dark Iron Dwarf", 35 => "Vulpera", 36 => "Mag'har Orc", 37 => "Mechagnome", 52 or 70 => "Dracthyr",
        84 or 85 => "Earthen",
        _ => "Unknown",
    };

    /// <summary>"alliance", "horde" or "" (Pandaren before they choose, unknown races).</summary>
    public static string Faction(int race) => race switch
    {
        1 or 3 or 4 or 7 or 11 or 22 or 25 or 29 or 30 or 32 or 34 or 37 or 52 or 84 => "alliance",
        2 or 5 or 6 or 8 or 9 or 10 or 26 or 27 or 28 or 31 or 35 or 36 or 70 or 85  => "horde",
        _ => "",
    };

    public static string Class(int id) => id switch
    {
        1 => "Warrior", 2 => "Paladin", 3 => "Hunter", 4 => "Rogue", 5 => "Priest", 6 => "Death Knight", 7 => "Shaman",
        8 => "Mage", 9 => "Warlock", 10 => "Monk", 11 => "Druid", 12 => "Demon Hunter", 13 => "Evoker",
        _ => "Unknown",
    };
}
