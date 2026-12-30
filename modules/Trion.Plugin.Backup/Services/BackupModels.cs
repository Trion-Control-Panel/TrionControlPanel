namespace Trion.Plugin.Backup.Services;

/// <summary>Where a backup goes.</summary>
public enum TargetKind { Folder, S3, WebDav, MySql }

/// <summary>
/// One destination. Which fields count depends on <see cref="Kind"/>; its secret (S3 secret key, WebDAV or MySQL
/// password) is kept in the host's secret store, not here.
/// </summary>
public sealed class BackupTarget
{
    public string     Id      { get; set; } = "";
    public string     Name    { get; set; } = "";
    public TargetKind Kind    { get; set; }
    public bool       Enabled { get; set; } = true;
    /// <summary>How many backups stay at this destination; 0 = all of them.</summary>
    public int        Keep    { get; set; } = 14;

    // Folder
    public string Path { get; set; } = "";

    // S3: Endpoint empty = Amazon's own
    public string Endpoint  { get; set; } = "";
    public string Region    { get; set; } = "us-east-1";
    public string Bucket    { get; set; } = "";
    public string Prefix    { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public bool   PathStyle { get; set; } = true;

    // WebDAV
    public string Url  { get; set; } = "";

    // WebDAV and MySQL
    public string User { get; set; } = "";

    // MySQL: a second server that gets the databases as they are
    public string Host           { get; set; } = "";
    public int    Port           { get; set; } = 3306;
    public bool   RequireTls     { get; set; }
    public string DatabasePrefix { get; set; } = "";

    public bool KeepsFiles => Kind != TargetKind.MySql;

    public BackupTarget Clone() => (BackupTarget)MemberwiseClone();
}

public enum ScheduleKind { Off, Daily, EveryHours }

public sealed class BackupOptions
{
    /// <summary>Every database of Trion's MySQL but the system's own; else only <see cref="Databases"/>.</summary>
    public bool         AllDatabases { get; set; } = true;
    public List<string> Databases    { get; set; } = [];
    /// <summary>The game servers' configuration files too.</summary>
    public bool         Configs      { get; set; } = true;
    /// <summary>Backup files are encrypted with the passphrase before they leave this machine.</summary>
    public bool         Encrypt      { get; set; }
    public ScheduleKind Schedule     { get; set; } = ScheduleKind.Off;
    /// <summary>The hour of the day (0 to 23, this machine's time) of a daily backup.</summary>
    public int          Hour         { get; set; } = 4;
    public int          EveryHours   { get; set; } = 6;
}

/// <summary>A text in English with its values, translated where it is shown (<c>T(Text, Args)</c>).</summary>
public sealed record Note(string Text, string[] Args)
{
    public static Note Of(string text, params object?[] args) =>
        new(text, args.Select(a => Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray());
}

/// <summary>Something went wrong that the person can act on; the message is a <see cref="Note"/>.</summary>
public sealed class BackupException(string text, params object?[] args) : Exception(string.Format(text, args))
{
    public Note Note { get; } = Note.Of(text, args);
}

public sealed record TargetResult(string Target, bool Ok, Note Message);

public sealed record BackupRun(
    DateTime At, bool Ok, bool Manual, string File, long Bytes, int Seconds, int Databases, int Configs,
    List<TargetResult> Targets, Note? Error);

/// <summary>A backup file at a destination.</summary>
public sealed record StoredBackup(string Name, long Bytes, DateTime? Modified)
{
    public bool Encrypted => Name.EndsWith(".tbk", StringComparison.Ordinal);
}

public sealed record ArchiveEntry(string Name, long Bytes);

/// <summary>What a backup file holds, after every part of it was read and compared with its checksum.</summary>
public sealed record BackupContents(
    DateTime? Created, string TrionVersion, IReadOnlyList<ArchiveEntry> Databases, IReadOnlyList<ArchiveEntry> Configs,
    IReadOnlyList<Note> Problems)
{
    public bool Intact => Problems.Count == 0;
}
