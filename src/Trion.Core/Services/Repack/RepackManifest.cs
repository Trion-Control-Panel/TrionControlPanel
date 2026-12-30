using System.Text.Json;
using System.Text.Json.Serialization;

namespace Trion.Core.Services.Repack;

/// <summary>One import of <see cref="RepackManifest.DatabaseSteps"/>: a .sql file of the package into one of its databases.</summary>
public sealed class RepackDatabaseStep
{
    [JsonPropertyName("database")] public string Database { get; init; } = "";
    /// <summary>Relative to the install folder, forward slashes.</summary>
    [JsonPropertyName("file")]     public string File     { get; init; } = "";
    /// <summary>
    /// Only in <see cref="RepackManifest.DatabaseUpdates"/>: the file's first statement fails when it does not fit the
    /// database (CMaNGOS' <c>ALTER TABLE db_version CHANGE COLUMN required_...</c>), which means "applied before, or not
    /// yet due" and is no error.
    /// </summary>
    [JsonPropertyName("guarded")]  public bool   Guarded  { get; init; }
}

/// <summary>
/// Deserialized from <c>repack-manifest.json</c> bundled inside each repack ZIP.
/// Written by RepackService's package step -- Trion reads it to auto-create the
/// required MySQL databases without any SQL files or batch scripts.
/// </summary>
public sealed class RepackManifest
{
    [JsonPropertyName("emulatorId")]       public string  EmulatorId       { get; init; } = "";
    [JsonPropertyName("baseType")]         public string  BaseType         { get; init; } = "";
    [JsonPropertyName("expansion")]        public string  Expansion        { get; init; } = "";
    [JsonPropertyName("realmName")]        public string  RealmName        { get; init; } = "";

    [JsonPropertyName("dbHost")]           public string  DbHost           { get; init; } = "127.0.0.1";
    [JsonPropertyName("dbPort")]           public string  DbPort           { get; init; } = "3306";
    [JsonPropertyName("dbUser")]           public string  DbUser           { get; init; } = "";
    [JsonPropertyName("dbPass")]           public string  DbPass           { get; init; } = "";

    [JsonPropertyName("authDatabase")]     public string  AuthDatabase     { get; init; } = "";
    [JsonPropertyName("worldDatabase")]    public string  WorldDatabase    { get; init; } = "";
    [JsonPropertyName("charDatabase")]     public string  CharDatabase     { get; init; } = "";

    /// <summary>Null when the emulator does not require a hotfix database (e.g. AzerothCore, CMaNGOS).</summary>
    [JsonPropertyName("hotfixDatabase")]   public string? HotfixDatabase   { get; init; }

    /// <summary>
    /// Standalone databases requested by included modules, beyond the core
    /// auth/world/characters/hotfix set. Empty when no included module needs one.
    /// </summary>
    [JsonPropertyName("extraDatabases")]   public List<string> ExtraDatabases { get; init; } = [];

    /// <summary>
    /// SQL files of the package to import into the new databases, in this order (the world database of cores that
    /// do not fill theirs themselves). Run by <see cref="RepackDatabaseImporter"/>; empty for AzerothCore and TrinityCore.
    /// </summary>
    [JsonPropertyName("databaseSteps")]    public List<RepackDatabaseStep> DatabaseSteps { get; init; } = [];

    /// <summary>
    /// SQL files run after the imports at every install, update, repair and Clear databases, in this order: database
    /// updates that know themselves whether they ran (vMaNGOS' migrations; CMaNGOS' core updates, <see cref="RepackDatabaseStep.Guarded"/>).
    /// </summary>
    [JsonPropertyName("databaseUpdates")]  public List<RepackDatabaseStep> DatabaseUpdates { get; init; } = [];

    [JsonPropertyName("serverExecutable")] public string  ServerExecutable { get; init; } = "worldserver.exe";
    [JsonPropertyName("authExecutable")]   public string  AuthExecutable   { get; init; } = "authserver.exe";
    [JsonPropertyName("worldConf")]        public string  WorldConf        { get; init; } = "worldserver.conf";
    [JsonPropertyName("authConf")]         public string  AuthConf         { get; init; } = "authserver.conf";

    [JsonPropertyName("builtAt")]          public string  BuiltAt          { get; init; } = "";

    // -- Convenience ----------------------------------------------------------

    /// <summary>
    /// Loads and deserializes <c>repack-manifest.json</c> from <paramref name="installPath"/>.
    /// Returns <c>null</c> when the file is absent or cannot be parsed.
    /// </summary>
    public static RepackManifest? Load(string installPath)
    {
        if (string.IsNullOrEmpty(installPath)) return null;
        var path = Path.Combine(installPath, "repack-manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) is not System.Text.Json.Nodes.JsonObject json) return null;
            FillDatabaseNames(json, installPath);
            // The package names the build machine's MySQL port; this machine's is the one that counts
            if (Trion.Core.Setup.LocalMySql.KnownPort is { } port) json["dbPort"] = port.ToString();
            return json.Deserialize<RepackManifest>();
        }
        catch { return null; }
    }

    /// <summary>
    /// A package built for a core that had no database names set in Phoenix has them empty in its manifest, while
    /// its config files name the databases the servers open: the names are then read from there, the last part of
    /// <c>LoginDatabaseInfo = "host;port;user;password;name"</c> (vMaNGOS: <c>LoginDatabase.Info</c>).
    /// </summary>
    private static void FillDatabaseNames(System.Text.Json.Nodes.JsonObject json, string installPath)
    {
        string Text(string key) => json[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        (string Field, string Key)[] wanted =
            [("authDatabase", "LoginDatabase"), ("worldDatabase", "WorldDatabase"), ("charDatabase", "CharacterDatabase")];
        if (wanted.All(w => Text(w.Field).Length > 0)) return;

        var confs = new[] { Text("worldConf"), Text("authConf") }.Select(n => n.Length > 0 ? n : null)
            .Append("worldserver.conf").Append("authserver.conf").OfType<string>()
            .Where(n => Path.GetFileName(n) == n).Distinct(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> dirs = [installPath, .. Directory.GetDirectories(installPath)];
        var lines = confs.SelectMany(n => dirs.Select(d => Path.Combine(d, n))).Where(File.Exists).SelectMany(File.ReadLines).ToList();
        foreach (var (field, key) in wanted)
        {
            if (Text(field).Length > 0) continue;
            var name = lines.Select(l => System.Text.RegularExpressions.Regex.Match(l,
                    @"^\s*" + key + @"\.?Info\s*=\s*""[^"";]*;[^"";]*;[^"";]*;[^"";]*;([A-Za-z0-9_]{1,64})""\s*$"))
                .FirstOrDefault(m => m.Success)?.Groups[1].Value;
            if (name is not null) json[field] = name;
        }
    }

    /// <summary>All database names this emulator requires, in creation order (deduplicated).</summary>
    public IEnumerable<string> AllDatabases()
    {
        IEnumerable<string> All()
        {
            if (!string.IsNullOrWhiteSpace(AuthDatabase))   yield return AuthDatabase;
            if (!string.IsNullOrWhiteSpace(WorldDatabase))  yield return WorldDatabase;
            if (!string.IsNullOrWhiteSpace(CharDatabase))   yield return CharDatabase;
            if (!string.IsNullOrWhiteSpace(HotfixDatabase)) yield return HotfixDatabase!;

            foreach (var db in ExtraDatabases)
                if (!string.IsNullOrWhiteSpace(db))
                    yield return db;
        }

        return All().Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
