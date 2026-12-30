using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Trion.Core.Services.Repack;

/// <summary>One file of a repack's package as Phoenix lists it: path (forward slashes), size, SHA-256, a config or not.</summary>
public sealed record RepackFile(
    [property: JsonPropertyName("path")]   string Path,
    [property: JsonPropertyName("size")]   long   Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("config")] bool   Config = false);

/// <summary>
/// Every file of one build of a repack (RepackService hashes them before it zips, Phoenix keeps the list). Trion
/// repairs and updates by it: only the files that are missing or differ are downloaded. The list an install was
/// brought to is kept in its folder (<see cref="LocalName"/>), so a later update knows which files were the
/// package's and can remove the ones a new version no longer has.
/// </summary>
public sealed record RepackFileList(
    [property: JsonPropertyName("version")]  string                    Version,
    [property: JsonPropertyName("files")]    IReadOnlyList<RepackFile> Files,
    [property: JsonPropertyName("zip_size")] long                      ZipSize = 0)
{
    public const string LocalName = "repack-files.json";

    /// <summary>The file's place under <paramref name="installDirectory"/>, or null for a path that is not a plain relative one.</summary>
    public static string? LocalPath(string installDirectory, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 500 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/')) return null;
        var parts = path.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)) return null;
        var root = System.IO.Path.GetFullPath(installDirectory).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, System.IO.Path.Combine(parts)));
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? full : null;
    }

    /// <summary>The list this install was last brought to; null when there is none (installed before lists existed).</summary>
    public static RepackFileList? LoadLocal(string installDirectory)
    {
        try
        {
            var file = System.IO.Path.Combine(installDirectory, LocalName);
            return File.Exists(file) ? JsonSerializer.Deserialize<RepackFileList>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void SaveLocal(string installDirectory) =>
        File.WriteAllText(System.IO.Path.Combine(installDirectory, LocalName), JsonSerializer.Serialize(this));

    /// <summary>True when the file on disk is the one the list names: same size, same SHA-256.</summary>
    public static async Task<bool> MatchesAsync(string fullPath, RepackFile file, CancellationToken ct)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length != file.Size) return false;
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
