using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Trion.Core.Infrastructure;
using Trion.Core.Services.Repack;

namespace Trion.Core.Setup;

/// <summary>
/// Brings an old Trion Desktop install (the retired WPF app) over to Trion Control Panel on Windows: its portable
/// MySQL with the repacks' databases (accounts, characters), the installed repacks, the extracted game data, the
/// WoW client folders, DDNS and the website's files. The installer finds the old install (its uninstall entry, or
/// Trion.Desktop.exe in a user's AppData) and writes <see cref="MarkerFile"/>; the setup wizard shows what was
/// found and moves what the user keeps ticked. Moved, not copied: same drive, so it is a rename, and the old app
/// is gone anyway (the installer turned its exe into Trion.exe). Nothing is deleted; whatever is not taken over
/// stays in the old folder.
/// </summary>
public static class DesktopTakeover
{
    public const string MarkerFile = "desktop-takeover.json";
    public const string DoneFile   = "desktop-takeover.done.json";

    private static readonly StringComparison PathCase = StringComparison.OrdinalIgnoreCase;

    // -- Finding it -------------------------------------------------------------------------------------------

    /// <summary>The old install the installer found, while it has not been taken over or skipped yet.</summary>
    public static string? FoundDirectory(string dataDirectory)
    {
        var marker = Path.Combine(dataDirectory, MarkerFile);
        if (!File.Exists(marker)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(marker));
            var dir = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() : null;
            return dir is { Length: > 0 } && File.Exists(Path.Combine(dir, "Settings.db")) ? Path.GetFullPath(dir) : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Done or skipped: the marker becomes the done file with what happened, so it is never asked again.</summary>
    public static void Close(string dataDirectory, IEnumerable<string> report)
    {
        var marker = Path.Combine(dataDirectory, MarkerFile);
        if (!File.Exists(marker)) return;
        string? dir = null;
        try { using var doc = JsonDocument.Parse(File.ReadAllText(marker)); dir = doc.RootElement.GetProperty("path").GetString(); }
        catch (Exception) { /* written by the installer; a broken one is closed all the same */ }
        File.WriteAllText(Path.Combine(dataDirectory, DoneFile), JsonSerializer.Serialize(
            new { path = dir, closed = DateTimeOffset.UtcNow, report = report.ToList() }, new JsonSerializerOptions { WriteIndented = true }));
        File.Delete(marker);
    }

    // -- What is there --------------------------------------------------------------------------------------------

    public sealed record MySqlFound(string Folder, string AdminUser, string AdminPassword, bool Usable, string? Why);
    public sealed record RepackFound(string Slug, string Folder, string Version, bool Enabled, RepackManifest? Manifest, bool Usable, string? Why);
    public sealed record GameDataFound(string Expansion, string Core, string Folder, bool Usable, string? Why);
    public sealed record DdnsFound(string Service, string Hostname, string Username, string Password, int IntervalMinutes, bool Enabled);
    public sealed record WebsiteFound(string Folder, int Files, int Port, bool Https, int HttpsPort);

    /// <summary>What an old install holds, read from its Settings.db and its folders; nothing is changed.</summary>
    public sealed record Plan(
        string                       Directory,
        MySqlFound?                  MySql,
        IReadOnlyList<RepackFound>   Repacks,
        IReadOnlyList<GameDataFound> GameData,
        IReadOnlyDictionary<string, string> GameClients,
        DdnsFound?                   Ddns,
        WebsiteFound?                Website)
    {
        public bool IsEmpty => MySql is null && Repacks.Count == 0 && GameData.Count == 0 && GameClients.Count == 0 &&
                               Ddns is null && Website is null;
    }

    /// <param name="appDirectory">The new Trion's program folder (its MySQL and web server live there).</param>
    /// <param name="dataDirectory">The new Trion's data folder (repacks, GameData).</param>
    public static Plan Read(string desktopDirectory, string appDirectory, string dataDirectory)
    {
        var settings = ReadSettings(Path.Combine(desktopDirectory, "Settings.db"));
        string Str(string name) => settings.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string name) => settings.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        int Int(string name, int fallback) => settings.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : fallback;
        Dictionary<string, T> Map<T>(string name)
        {
            var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            if (settings.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object)
                foreach (var p in v.EnumerateObject())
                    if (p.Value.Deserialize<T>() is { } value) map[p.Name] = value;
            return map;
        }

        // MySQL: the portable copy in <old>\database (bin + data), the same layout the new Trion uses
        MySqlFound? mysql = null;
        var oldDb = Path.Combine(desktopDirectory, "database");
        if (Directory.Exists(Path.Combine(oldDb, "data")) && File.Exists(Path.Combine(oldDb, "bin", "mysqld.exe")))
        {
            var target = Path.Combine(appDirectory, "database", "data");
            mysql = Directory.Exists(target)
                ? new MySqlFound(oldDb, "root", "", false, "Trion already has a MySQL of its own here.")
                : new MySqlFound(oldDb, Str("MySqlAdminUser") is { Length: > 0 } u ? u : "root", Str("MySqlAdminPassword"), true, null);
        }

        // Repacks: installed and still on disk
        var paths    = Map<string>("RepackInstallPaths");
        var versions = Map<string>("RepackVersion");
        var enabled  = Map<bool>("RepackEnabled");
        var repacks  = new List<RepackFound>();
        foreach (var (slug, installed) in Map<bool>("RepackInstalled"))
        {
            if (!installed || !SafeName(slug)) continue;
            var folder = paths.TryGetValue(slug, out var p) && p.Length > 0 ? p : Path.Combine(desktopDirectory, "servers", slug);
            if (!Directory.Exists(folder)) continue;
            var manifest = RepackManifest.Load(folder);
            var target   = Path.Combine(dataDirectory, "repacks", slug);
            var why = Directory.Exists(target) ? "A repack with this name is already in Trion's folder."
                    : FindServer(folder, manifest?.ServerExecutable, "worldserver") is null ? "Its world server program is missing."
                    : null;
            repacks.Add(new RepackFound(slug, Path.GetFullPath(folder), versions.GetValueOrDefault(slug, ""),
                enabled.GetValueOrDefault(slug), manifest, why is null, why));
        }

        // Game data: GameData\<expansion>\<core>, extracted once per core (the same layout as now)
        var gameData = new List<GameDataFound>();
        var oldData  = Path.Combine(desktopDirectory, "GameData");
        if (Directory.Exists(oldData))
            foreach (var exp in Directory.GetDirectories(oldData))
                foreach (var core in Directory.GetDirectories(exp))
                {
                    if (!Directory.EnumerateFileSystemEntries(core).Any()) continue;
                    var e = Path.GetFileName(exp); var c = Path.GetFileName(core);
                    var target = Path.Combine(dataDirectory, "GameData", e, c);
                    gameData.Add(new GameDataFound(e, c, core, !Directory.Exists(target),
                        Directory.Exists(target) ? "Trion already has game data for this core." : null));
                }

        var clients = Map<string>("GameClientPaths").Where(kv => kv.Value.Length > 0 && Directory.Exists(kv.Value))
            .ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value);

        DdnsFound? ddns = null;
        if (Str("DDNSDomain") is { Length: > 0 } host && host != "N/A")
            ddns = new DdnsFound(Str("DDNSServiceName") is { Length: > 0 } s ? s : "DuckDNS", host,
                Str("DDNSUsername") == "N/A" ? "" : Str("DDNSUsername"), Str("DDNSPassword") == "N/A" ? "" : Str("DDNSPassword"),
                Math.Max(1, Int("DDNSInterval", 300) / 60), Bool("DDNSRunOnStartup"));

        WebsiteFound? website = null;
        var www = Path.Combine(desktopDirectory, "webserver", "www");
        if (Directory.Exists(www) && Directory.EnumerateFiles(www, "*", SearchOption.AllDirectories).Take(10_000).Count() is var n and > 0)
            website = new WebsiteFound(www, n, Int("WebServerPort", 80), Bool("EnableHttps"), Int("HttpsPort", 443));

        return new Plan(Path.GetFullPath(desktopDirectory), mysql, repacks, gameData, clients, ddns, website);
    }

    /// <summary>The AppConfig row's JSON (one row, Id 1). The file is opened read-only.</summary>
    internal static JsonElement ReadSettings(string settingsDb)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = settingsDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Data FROM AppConfig WHERE Id = 1";
        var json = cmd.ExecuteScalar() as string ?? "{}";
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // -- Taking it over ------------------------------------------------------------------------------------------

    /// <summary>What the user kept ticked.</summary>
    public sealed record Choices(bool MySql, IReadOnlySet<string> Repacks, bool GameData, bool GameClients, bool Ddns, bool Website);

    /// <summary>Where the moved pieces are registered: the new Trion's own stores.</summary>
    public sealed record Targets(
        string AppDirectory,
        string DataDirectory,
        IInfraSettings Infra,
        Func<InstalledRepack, Task> AddRepack,
        Func<string, Task> ChooseRepack,
        Func<string, string, Task> SaveGameClient,
        Func<DdnsFound, Task> SaveDdns);

    /// <summary>
    /// Moves what was chosen and registers it; returns one line per step for the user (and the done file). Programs
    /// still running from the old folder are stopped first: MySQL cleanly (SHUTDOWN), game servers by force (the old
    /// app is closed, so nothing else would stop them).
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyAsync(Plan plan, Choices choices, Targets to, Action<string>? progress = null,
                                                              CancellationToken ct = default)
    {
        var report = new List<string>();
        void Say(string line) { report.Add(line); progress?.Invoke(line); }

        await StopProgramsAsync(plan, Say, ct);

        // MySQL first: the repacks' configs point at it (127.0.0.1:3306, as before)
        if (choices.MySql && plan.MySql is { Usable: true } mysql)
        {
            var target = Path.Combine(to.AppDirectory, "database");
            if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target);
            if (Directory.Exists(target))
                Say("MySQL: not moved, Trion's folder already has a database folder.");
            else
            {
                MoveDirectory(mysql.Folder, target);
                to.Infra.DBInstalled  = true;
                to.Infra.DBLocation   = target;
                to.Infra.DBWorkingDir = Path.Combine(target, "bin");
                to.Infra.DBExeLoc     = Path.Combine(target, "bin", "mysqld.exe");
                to.Infra.DBExeName    = "mysqld";
                if (mysql.AdminPassword.Length > 0) to.Infra.MySqlAdminPassword = mysql.AdminPassword;
                to.Infra.Save();
                Say("MySQL with the repacks' databases (accounts, characters) taken over.");
            }
        }

        var oldGameData = Path.Combine(plan.Directory, "GameData");
        var newGameData = Path.Combine(to.DataDirectory, "GameData");
        if (choices.GameData)
            foreach (var g in plan.GameData.Where(g => g.Usable))
            {
                MoveDirectory(g.Folder, Path.Combine(newGameData, g.Expansion, g.Core));
                Say($"Game data for {g.Core} ({g.Expansion}) taken over.");
            }

        foreach (var r in plan.Repacks.Where(r => r.Usable && choices.Repacks.Contains(r.Slug)))
        {
            var target = Path.Combine(to.DataDirectory, "repacks", r.Slug);
            MoveDirectory(r.Folder, target);
            var rewritten = RewritePaths(target, [(r.Folder, target), (oldGameData, newGameData)]);
            var m = r.Manifest;
            await to.AddRepack(new InstalledRepack(
                Slug:             r.Slug,
                EmulatorId:       m?.EmulatorId ?? "",
                Name:             Title(r.Slug),
                EmulatorName:     m is { BaseType.Length: > 0 } ? m.BaseType : m?.EmulatorId ?? "",
                Expansion:        m?.Expansion ?? "",
                Version:          r.Version,
                AccessType:       "account",
                InstallDirectory: target,
                WorldExecutable:  FindServer(target, m?.ServerExecutable, "worldserver"),
                AuthExecutable:   FindServer(target, m?.AuthExecutable, "authserver"),
                InstalledAt:      DateTimeOffset.UtcNow));
            if (r.Enabled) await to.ChooseRepack(r.Slug);
            Say($"Repack {Title(r.Slug)} taken over{(rewritten > 0 ? $" ({rewritten} config files pointed at its new folder)" : "")}.");
        }

        if (choices.GameClients)
            foreach (var (exp, path) in plan.GameClients)
            {
                await to.SaveGameClient(exp, path);
                Say($"WoW client for {exp}: {path}");
            }

        if (choices.Ddns && plan.Ddns is { } ddns)
        {
            await to.SaveDdns(ddns);
            Say($"DDNS ({ddns.Service}, {ddns.Hostname}) taken over.");
        }

        if (choices.Website && plan.Website is { } site)
        {
            var copied = CopyMissing(site.Folder, Path.Combine(to.AppDirectory, "webserver", "www"));
            to.Infra.WebServerPort = site.Port;
            to.Infra.EnableHttps   = site.Https;
            to.Infra.HttpsPort     = site.HttpsPort;
            to.Infra.Save();
            Say($"Website: {copied} files copied (existing files kept).");
        }

        return report;
    }

    // -- Helpers -----------------------------------------------------------------------------------------------

    /// <summary>MySQL with its own SHUTDOWN (it saves its data), then whatever else still runs from the old folder.</summary>
    private static async Task StopProgramsAsync(Plan plan, Action<string> say, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        var running = RunningFrom(plan.Directory);
        if (running.Count == 0) return;

        if (plan.MySql is { } mysql && running.Any(p => Name(p).Equals("mysqld", PathCase)))
        {
            try
            {
                var cs = new MySqlConnectionStringBuilder { Server = "127.0.0.1", Port = 3306, UserID = mysql.AdminUser,
                    Password = mysql.AdminPassword, ConnectionTimeout = 5 }.ConnectionString;
                await using var conn = new MySqlConnection(cs);
                await conn.OpenAsync(ct);
                await using var cmd = new MySqlCommand("SHUTDOWN", conn);
                await cmd.ExecuteNonQueryAsync(ct);
                foreach (var p in running.Where(p => Name(p).Equals("mysqld", PathCase)))
                    await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
                say("The old MySQL was shut down.");
            }
            catch (Exception) { /* not reachable with its login: stopped below */ }
        }

        foreach (var p in RunningFrom(plan.Directory))
        {
            try
            {
                var name = Name(p);
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
                say($"Stopped {name}, which still ran from the old folder.");
            }
            catch (Exception) { /* gone meanwhile */ }
        }
        await Task.Delay(1000, ct);   // Windows lets go of the files a moment after
    }

    private static List<Process> RunningFrom(string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        var list = new List<Process>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.MainModule?.FileName is { } file && file.StartsWith(root, PathCase)) list.Add(p);
                else p.Dispose();
            }
            catch (Exception) { p.Dispose(); }   // a system process: not ours
        }
        return list;
    }

    private static string Name(Process p) { try { return p.ProcessName; } catch (Exception) { return "a program"; } }

    /// <summary>A rename on the same drive; else copied, then the original removed.</summary>
    internal static void MoveDirectory(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(to))!);
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), PathCase))
        {
            Directory.Move(from, to);
            return;
        }
        CopyMissing(from, to);
        Directory.Delete(from, recursive: true);
    }

    /// <summary>Copies every file that is not at the target yet; returns how many.</summary>
    internal static int CopyMissing(string from, string to)
    {
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, file));
            if (File.Exists(dest)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Points the moved repack's configs (*.conf, also one folder down) at the new folders: every path that began with an
    /// old folder, written with \ or /. Returns how many files changed.
    /// </summary>
    internal static int RewritePaths(string folder, IReadOnlyList<(string From, string To)> moves)
    {
        var changed = 0;
        IEnumerable<string> dirs = [folder, .. Directory.GetDirectories(folder)];
        foreach (var conf in dirs.SelectMany(d => Directory.GetFiles(d, "*.conf")))
        {
            var text = File.ReadAllText(conf);
            var updated = text;
            foreach (var (from, to) in moves)
            {
                var f = Path.GetFullPath(from).TrimEnd('\\', '/');
                var t = Path.GetFullPath(to).TrimEnd('\\', '/');
                updated = ReplaceIgnoreCase(updated, f, t);
                updated = ReplaceIgnoreCase(updated, f.Replace('\\', '/'), t.Replace('\\', '/'));
            }
            if (updated == text) continue;
            File.WriteAllText(conf, updated);
            changed++;
        }
        return changed;
    }

    private static string ReplaceIgnoreCase(string text, string from, string to) =>
        from.Length == 0 ? text : text.Replace(from, to, PathCase);

    private static string? FindServer(string folder, string? hint, string name) =>
        InstalledRepackStore.FindExecutable(folder, hint, [name]);

    private static bool SafeName(string slug) =>
        slug.Length is > 0 and <= 100 && slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>"single-player-wotlk" -> "Single Player Wotlk": Desktop kept no names; the catalog's name shows once it is listed.</summary>
    public static string Title(string slug) =>
        string.Join(' ', slug.Split('-', '_', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}
