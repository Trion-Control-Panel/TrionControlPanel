using System.Text.Json;

namespace Trion.Core.Setup;

/// <summary>
/// Manages the agent-secrets.json file that carries the HMAC shared key between
/// Trion.Web and Trion.Agent.  The file is written once by the setup wizard and
/// read by both processes at startup via AddJsonFile.
///
/// Location:
///   Windows : %ProgramData%\Trion\agent-secrets.json
///   Linux   : agent-secrets.json in <see cref="LinuxStateDirectory"/> (/var/lib/trion under the
///             service); an existing /etc/trion/agent-secrets.json from older installs is kept.
/// </summary>
public static class AgentSecretsFile
{
    private const string LegacyLinuxPath = "/etc/trion/agent-secrets.json";

    public static string FilePath { get; } = OperatingSystem.IsWindows()
        ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Trion", "agent-secrets.json")
        : new[] { LegacyLinuxPath, Path.Combine(LinuxStateDirectory.ServicePath, "agent-secrets.json") }
              .FirstOrDefault(File.Exists)   // the root agent may start before /var/lib/trion exists
          ?? Path.Combine(LinuxStateDirectory.Path, "agent-secrets.json");

    /// <summary>
    /// Generates a cryptographically random 256-bit key and writes it to the
    /// secrets file.  Returns the generated key string.
    /// </summary>
    public static string GenerateAndWrite()
    {
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Write(key);
        return key;
    }

    /// <summary>Writes an existing key to the secrets file (overwrites if present).</summary>
    public static void Write(string hmacKey)
    {
        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(
            new { Agent = new { HmacSharedKey = hmacKey } },
            new JsonSerializerOptions { WriteIndented = true });

        File.WriteAllText(FilePath, json);
        // 0640: the owner (Trion.Web, user trion) and the trion group, which the agent runs with.
        // The agent is root but without CAP_DAC_OVERRIDE (its unit's CapabilityBoundingSet), so
        // with 0600 it could not read the key at all.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    }

    /// <summary>The key in the secrets file, or null (no file, or no key in it).</summary>
    public static string? ReadKey()
    {
        if (!Exists) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("Agent", out var a) && a.TryGetProperty("HmacSharedKey", out var k)
                ? k.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>True when the secrets file exists on disk.</summary>
    public static bool Exists => File.Exists(FilePath);
}
