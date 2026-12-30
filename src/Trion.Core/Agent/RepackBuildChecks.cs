using System.Text.RegularExpressions;

namespace Trion.Core.Agent;

/// <summary>
/// The checks every repack build passes (<see cref="RepackBuildSpec"/>): Trion.Web runs them before it
/// creates anything, Trion Agent again before it starts the build. Only values that pass reach the
/// build script, so none holds a quote, a newline or a login.
/// </summary>
public static partial class RepackBuildChecks
{
    /// <summary>What the build script has a recipe for; "other" is cmake + make install only.</summary>
    public static readonly string[] Kinds = ["azerothcore", "trinitycore", "cmangos", "vmangos", "ascemu", "other"];

    /// <summary>
    /// The expansions a server can be built for: classic to wotlk (AzerothCore, the MaNGOS family, TrinityCore 3.3.5),
    /// the later ones for TrinityCore's other branches (cata_classic, master) and its forks (ArgusCore: legion) and for
    /// AscEmu, whose one build serves each of them (the expansion becomes its realm's ClientVersion).
    /// </summary>
    public static readonly string[] Expansions = ["classic", "tbc", "wotlk", "cata", "mop", "wod", "legion", "bfa", "sl", "df", "tww", "midnight"];

    /// <summary>The expansions each core type can be: AzerothCore and CMaNGOS classic to wotlk (as before), vMaNGOS classic.</summary>
    public static IReadOnlyList<string> ExpansionsOf(string kind) => kind switch
    {
        "azerothcore" or "cmangos" => ["classic", "tbc", "wotlk"],
        "vmangos"     => ["classic"],
        _             => Expansions,
    };

    public static bool IsBuildId(string? id) => id is not null && BuildId().IsMatch(id);

    /// <summary>A repository's own name, the folder a module is cloned into: "mod-ah-bot" of ".../mod-ah-bot.git".</summary>
    public static string RepoName(string url)
    {
        var last = url.TrimEnd('/').Split('/').Last();
        return last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
    }

    public static bool IsInstallDir(string dir) => InstallDirPattern().IsMatch(dir);

    /// <summary>
    /// A configuration file inside a server's folder, relative, with '/': letters, digits, '_', '-', '.' in each part, no
    /// part starting with a dot (so no ".."), at most four folders deep, ending in .conf (or .conf.dist to read).
    /// </summary>
    public static bool IsConfigPath(string? path, bool allowDist = false) =>
        path is not null && path.Length <= 200 && ConfigPath().IsMatch(path)
        && (path.EndsWith(".conf", StringComparison.Ordinal) || (allowDist && path.EndsWith(".conf.dist", StringComparison.Ordinal)));

    /// <summary>An https git address with no login in it and no "..": the only kind the builder clones.</summary>
    public static bool IsGitUrl(string? url) =>
        url is not null && GitUrl().IsMatch(url) && !url.Split('/').Contains("..") && !url.Contains('@');

    /// <summary>Why <paramref name="spec"/> may not be built, or null.</summary>
    public static string? Validate(string? id, RepackBuildSpec? spec)
    {
        if (id is null || !BuildId().IsMatch(id)) return "Bad build id.";
        if (spec is null) return "No build given.";
        if (!Kinds.Contains(spec.Kind)) return $"Unknown core type '{spec.Kind}'.";
        if (!IsGitUrl(spec.RepoUrl)) return "The core's git address must be an https address (https://host/owner/repo), with no login in it.";
        if (!Branch().IsMatch(spec.Branch) || spec.Branch.Contains("..")) return "Bad branch.";
        if (!ExpansionsOf(spec.Kind).Contains(spec.Expansion))
            return $"The expansion must be one of: {string.Join(", ", ExpansionsOf(spec.Kind))}.";
        if (spec.Modules.Length > 0 && spec.Kind != "azerothcore") return "Only AzerothCore takes modules; build other cores from a fork that has them.";
        if (spec.Modules.Length > 40) return "Too many modules.";
        foreach (var m in spec.Modules)
        {
            if (!ModuleName().IsMatch(m.Name)) return $"Bad module name '{m.Name}'.";
            if (!IsGitUrl(m.RepoUrl)) return $"The module {m.Name} needs an https git address with no login in it.";
        }
        if (spec.Modules.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != spec.Modules.Length) return "A module is listed twice.";
        // Each is cloned into a folder named after its repository: two of the same name would collide
        if (spec.Modules.Select(m => RepoName(m.RepoUrl)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != spec.Modules.Length)
            return "Two modules come from repositories of the same name.";
        if (spec.Kind == "cmangos" ? !IsGitUrl(spec.DbRepoUrl) : spec.DbRepoUrl is not null)
            return spec.Kind == "cmangos" ? "CMaNGOS needs its world database repository (https)." : "Only CMaNGOS takes a database repository.";
        if (spec.ClientPath is not null && (!ClientPath().IsMatch(spec.ClientPath) || spec.ClientPath.Split('/').Contains("..")))
            return "The WoW client folder must be a full path (letters, digits, spaces and _ . / + -).";
        if (spec.DataZip is not null && !IsDataZip(spec.DataZip))
            return "The map data zip must be an https address or a full path on this server, ending in .zip, with no login in it.";
        if (spec.DataZip is not null && spec.ClientPath is not null) return "Take the map data from a client folder or a zip, not both.";
        if (!InstallDirPattern().IsMatch(spec.InstallDir)) return "The install folder must be /var/lib/trion/repacks/<name>.";
        if (spec.DbHost is not ("127.0.0.1" or "localhost")) return "The database must be on this server.";
        if (spec.DbPort is < 1 or > 65535) return "Bad database port.";
        if (!DbName().IsMatch(spec.DbUser)) return "Bad database user.";
        if (!Password().IsMatch(spec.DbPassword)) return "Bad database password.";
        foreach (var db in new[] { spec.AuthDatabase, spec.WorldDatabase, spec.CharacterDatabase, spec.LogsDatabase })
            if (!DbName().IsMatch(db)) return $"Bad database name '{db}'.";
        if (spec.HotfixDatabase is not null && (spec.Kind is not ("trinitycore" or "other") || !DbName().IsMatch(spec.HotfixDatabase)))
            return spec.Kind is not ("trinitycore" or "other") ? "Only TrinityCore has a hotfixes database." : $"Bad database name '{spec.HotfixDatabase}'.";
        if (spec.SqlImports is { } imports)
        {
            if (imports.Length > 60) return "Too many SQL imports.";
            foreach (var i in imports)
            {
                if (SqlImportProblem(i) is { } why) return why;
                if (i.StartsWith("hotfixes|", StringComparison.Ordinal) && spec.HotfixDatabase is null) return $"{spec.Kind} has no hotfixes database.";
            }
        }
        if (spec.ConfigValues is { } values)
        {
            if (values.Length > 80) return "Too many configuration values.";
            foreach (var v in values)
                if (ConfigValueProblem(v) is { } why) return why;
        }
        if (!RealmName().IsMatch(spec.RealmName)) return "The realm name may hold letters, digits, spaces and . _ - (up to 32).";
        if (spec.Jobs is < 1 or > 64) return "Bad number of compile jobs.";
        if (spec.CmakeOptions is { } options)
        {
            if (options.Length > 80) return "Too many build options.";
            foreach (var o in options)
            {
                if (!CmakeOption().IsMatch(o)) return $"Bad build option '{o}': NAME=VALUE, the value without spaces or quotes.";
                if (o.StartsWith("CMAKE_INSTALL_PREFIX=", StringComparison.OrdinalIgnoreCase)) return "The install folder is Trion's to set.";
            }
        }
        return null;
    }

    /// <summary>Why an SQL import ("database|source") may not run, or null: a database the build has, and a relative path in the source or an https file.</summary>
    public static string? SqlImportProblem(string line)
    {
        var parts = line.Split('|');
        if (parts.Length != 2 || parts[0] is not ("auth" or "world" or "characters" or "logs" or "hotfixes"))
            return $"Bad SQL import '{line}': database|source, the database auth, world, characters, logs or hotfixes.";
        var src = parts[1];
        if (src.StartsWith("https://", StringComparison.Ordinal))
            return DataUrl().IsMatch(src) && SqlFile().IsMatch(src) && !src.Split('/').Contains("..")
                ? null : $"Bad SQL import '{line}': an https address (no login) of a .sql, .gz, .zip or .7z file.";
        return SourcePath().IsMatch(src) && !src.Split('/').Contains("..")
            ? null : $"Bad SQL import '{line}': a file or folder of the source as a relative path (letters, digits and _ . / + -).";
    }

    /// <summary>Why a configuration value ("file.conf|Key|Value") may not be set, or null. The value holds no quote, backslash, & or |.</summary>
    public static string? ConfigValueProblem(string line) =>
        ConfigValue().IsMatch(line) && !line.Split('|')[0].Split('/').Contains("..")
            ? null : $"Bad configuration value '{line}': file.conf|Key|Value, the value without quotes, backslashes, & or |.";

    [GeneratedRegex(@"[.](sql|gz|zip|7z)$", RegexOptions.IgnoreCase)]
    private static partial Regex SqlFile();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_./+-]{0,200}$")]
    private static partial Regex SourcePath();

    [GeneratedRegex(@"^(modules/)?[A-Za-z0-9_.-]{1,60}[.]conf[|][A-Za-z][A-Za-z0-9_.]{0,100}[|][A-Za-z0-9 _./:;,@+=*{}()\[\]#%!?~-]{0,300}$")]
    private static partial Regex ConfigValue();

    // NAME=VALUE: a CMake variable and a plain value (letters, digits and _ . / + : , -), no spaces or quotes
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}=[A-Za-z0-9_./+:,-]{0,200}$")]
    private static partial Regex CmakeOption();

    public static bool IsCmakeOption(string option) => CmakeOption().IsMatch(option);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex BuildId();

    // https://host[:port]/owner/repo[...][.git]: segments of letters, digits and . _ ~ + -
    [GeneratedRegex(@"^https://[A-Za-z0-9][A-Za-z0-9.-]{0,252}(:[0-9]{1,5})?(/[A-Za-z0-9._~+-]{1,100}){2,6}/?$")]
    private static partial Regex GitUrl();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/-]{0,63}$")]
    private static partial Regex Branch();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex ModuleName();

    [GeneratedRegex(@"^/[A-Za-z0-9 _./+-]{1,200}$")]
    private static partial Regex ClientPath();

    /// <summary>A map data zip: https://host/path...zip (no login, query or "..") or a full path ending in .zip.</summary>
    public static bool IsDataZip(string? value) =>
        value is not null && value.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !value.Split('/').Contains("..")
        && (DataUrl().IsMatch(value) || ClientPath().IsMatch(value));

    [GeneratedRegex(@"^https://[A-Za-z0-9][A-Za-z0-9.-]{0,252}(:[0-9]{1,5})?(/[A-Za-z0-9._~+%-]{1,200}){1,12}$")]
    private static partial Regex DataUrl();

    [GeneratedRegex(@"^/var/lib/trion/repacks/[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex InstallDirPattern();

    [GeneratedRegex(@"^(?:[A-Za-z0-9_-][A-Za-z0-9_.-]{0,63}/){0,4}[A-Za-z0-9_-][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex ConfigPath();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,32}$")]
    private static partial Regex DbName();

    [GeneratedRegex(@"^[A-Za-z0-9]{16,64}$")]
    private static partial Regex Password();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,31}$")]
    private static partial Regex RealmName();

}
