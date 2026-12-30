using Trion.Core.Abstractions.Services;
using Trion.Core.Services.Repack;

namespace Trion.Core.Services.Orchestration;

public enum ServerRole { World, Auth }

/// <summary>A startable server process the host knows about.</summary>
public sealed record RegisteredServer(string Id, ServerRole Role, InstalledRepack Repack, EmulatorProfile Profile);

/// <summary>
/// Derives the startable server profiles from <see cref="InstalledRepackStore"/>:
/// one World and one Auth profile per installed repack, with ids
/// <c>"{slug}:world"</c> / <c>"{slug}:auth"</c>. Starting by id through this
/// registry is the only way plugins can launch a process -- the executable
/// path always comes from what the host itself installed.
/// </summary>
public sealed class ServerProfileRegistry
{
    private readonly InstalledRepackStore _repacks;

    public ServerProfileRegistry(InstalledRepackStore repacks) => _repacks = repacks;

    public async Task<IReadOnlyList<RegisteredServer>> GetAllAsync(CancellationToken ct = default)
    {
        var result = new List<RegisteredServer>();
        foreach (var repack in await _repacks.GetAllAsync(ct))
        {
            if (Build(repack, ServerRole.Auth)  is { } auth)  result.Add(auth);
            if (Build(repack, ServerRole.World) is { } world) result.Add(world);
        }
        return result;
    }

    public async Task<RegisteredServer?> FindAsync(string profileId, CancellationToken ct = default) =>
        (await GetAllAsync(ct)).FirstOrDefault(s => s.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));

    public static string IdFor(string slug, ServerRole role) =>
        $"{slug}:{(role == ServerRole.World ? "world" : "auth")}";

    private static RegisteredServer? Build(InstalledRepack repack, ServerRole role)
    {
        var exe = role == ServerRole.World ? repack.WorldExecutable : repack.AuthExecutable;
        if (string.IsNullOrWhiteSpace(exe)) return null;

        var id      = IdFor(repack.Slug, role);
        var profile = new EmulatorProfile(
            Id:               id,
            DisplayName:      $"{repack.Name} – {(role == ServerRole.World ? "World" : "Auth")}",
            Type:             GuessType(repack.EmulatorName),
            ExecutablePath:   exe,
            WorkingDirectory: WorkingDirectoryFor(exe, repack.InstallDirectory));

        return new RegisteredServer(id, role, repack, profile);
    }

    /// <summary>
    /// Where a server program starts: its own folder, unless the install keeps its configuration in a "configs" folder
    /// beside the program's folder and not in it. ArgusCore opens "configs/bnetserver.conf" relative to where it is
    /// started, and installs its programs in bin/ with configs/ next to bin/; started in bin/ it stops at once with
    /// "cannot open file".
    /// </summary>
    internal static string WorkingDirectoryFor(string exe, string installDirectory)
    {
        var own = Path.GetDirectoryName(exe) ?? installDirectory;
        try
        {
            if (!Directory.Exists(Path.Combine(own, "configs"))
                && !string.Equals(Path.GetFullPath(own), Path.GetFullPath(installDirectory), StringComparison.Ordinal)
                && Directory.Exists(Path.Combine(installDirectory, "configs")))
                return installDirectory;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return own;
    }

    private static EmulatorType GuessType(string emulatorName) =>
        emulatorName.Contains("azeroth", StringComparison.OrdinalIgnoreCase) ? EmulatorType.AzerothCore
        : emulatorName.Contains("mangos", StringComparison.OrdinalIgnoreCase) ? EmulatorType.CMaNGOS
        : EmulatorType.TrinityCore;
}
