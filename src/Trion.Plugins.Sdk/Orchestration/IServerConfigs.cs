using System.Text;
using System.Text.RegularExpressions;

namespace Trion.Plugins.Sdk.Orchestration;

/// <summary>
/// The configuration files (<c>*.conf</c>) of an installed server (a repack, a built or a custom server), for Server
/// Control's editor (SDK 2.11; host-provided). Files are named by their path inside the server's folder
/// ("configs/worldserver.conf", "etc/modules/playerbots.conf"); the host refuses anything outside it.
/// </summary>
public interface IServerConfigs
{
    /// <summary>Every <c>.conf</c> file of the server, and every <c>.conf.dist</c> that has no <c>.conf</c> yet.</summary>
    Task<IReadOnlyList<ServerConfigFile>> ListAsync(string repackSlug, CancellationToken ct = default);

    /// <summary>The file's text. A <c>.conf</c> that is not there yet reads as its <c>.conf.dist</c>.</summary>
    Task<string> ReadAsync(string repackSlug, string path, CancellationToken ct = default);

    /// <summary>Writes the <c>.conf</c> (never a <c>.dist</c>); the file before is kept as <c>.conf.bak</c>.</summary>
    Task SaveAsync(string repackSlug, string path, string text, CancellationToken ct = default);
}

/// <param name="Path">Inside the server's folder, with '/' ("configs/worldserver.conf"); always the .conf name.</param>
/// <param name="FromDist">Only its .conf.dist exists: the first save creates the .conf.</param>
public sealed record ServerConfigFile(string Path, long Size, bool FromDist)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>One "Key = Value" line of a .conf file.</summary>
/// <param name="Line">Its line number (0-based) in the text.</param>
/// <param name="Section">The [section] it is in ("worldserver"), or empty.</param>
/// <param name="Help">The comment block right above it, without the '#' marks.</param>
/// <param name="Quoted">The value was written in double quotes (a text value).</param>
public sealed record ServerConfigEntry(int Line, string Section, string Key, string Value, string Help, bool Quoted);

/// <summary>Reads and changes the "Key = Value" lines of a WoW server's .conf file, keeping everything else as it is.</summary>
public static partial class ServerConfigText
{
    /// <summary>The largest file Trion opens (2 MB; worldserver.conf is about 200 KB).</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    public static IReadOnlyList<ServerConfigEntry> Parse(string text)
    {
        var lines   = SplitLines(text);
        var entries = new List<ServerConfigEntry>();
        var help    = new List<string>();
        var section = "";
        var gap     = false;   // a blank line since the last comment: the next comment starts a new block
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            // The servers' files put a blank line between a key's comment and the key: the comment still belongs to it
            if (line.Length == 0) { gap = true; continue; }
            if (line.StartsWith('#'))
            {
                if (gap) { help.Clear(); gap = false; }
                var c = line.TrimStart('#').Trim();
                // Ruler lines ("####", "#   ---") carry nothing
                if (c.Length > 0 && !RulerLine().IsMatch(c)) help.Add(c);
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); help.Clear(); gap = false; continue; }
            var m = EntryLine().Match(line);
            if (m.Success)
            {
                var raw    = m.Groups[2].Value.Trim();
                var quoted = raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"';
                entries.Add(new(i, section, m.Groups[1].Value, quoted ? raw[1..^1] : raw, string.Join("\n", help), quoted));
            }
            help.Clear();
            gap = false;
        }
        return entries;
    }

    /// <summary>
    /// The text with these keys set (key -> new value): each key's line is rewritten in place, quoted when it was
    /// quoted before or the value is not a number; a key that is not there is appended at the end.
    /// </summary>
    public static string Set(string text, IReadOnlyDictionary<string, string> values)
    {
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines   = SplitLines(text).ToList();
        var byKey   = Parse(text).GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var (key, value) in values)
        {
            CheckValue(key, value);
            if (byKey.TryGetValue(key, out var e)) lines[e.Line] = Format(key, value, e.Quoted);
            else missing.Add(Format(key, value, quoted: false));
        }
        if (missing.Count > 0)
        {
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.AddRange(missing);
            lines.Add("");
        }
        return string.Join(newline, lines);
    }

    /// <summary>Why a value cannot go into a .conf line, or null: a line break or a double quote would break the file.</summary>
    public static string? Problem(string value) =>
        value.IndexOfAny(['\r', '\n']) >= 0 ? "A value cannot span lines."
        : value.Contains('"') ? "A value cannot contain a double quote (\")."
        : null;

    private static void CheckValue(string key, string value)
    {
        if (!KeyName().IsMatch(key)) throw new ArgumentException($"'{key}' is not a configuration key.");
        if (Problem(value) is { } p) throw new ArgumentException($"{key}: {p}");
    }

    private static string Format(string key, string value, bool quoted) =>
        quoted || !NumberValue().IsMatch(value) ? $"{key} = \"{value}\"" : $"{key} = {value}";

    private static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Split('\n');

    /// <summary>Text for a file: UTF-8 without a byte order mark (the servers read it as plain text).</summary>
    public static byte[] Encode(string text) => new UTF8Encoding(false).GetBytes(text);

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_.]*)\s*=(.*)$")]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.]{0,199}$")]
    private static partial Regex KeyName();

    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex NumberValue();

    [GeneratedRegex(@"^[-=#*_\s]+$")]
    private static partial Regex RulerLine();
}
