namespace Trion.Plugins.Sdk.Orchestration;

/// <summary>A WoW server the user set up or built themselves, registered with Trion (Custom Servers module). SDK 2.6.</summary>
/// <param name="Id">Its repack slug ("custom-..."): <see cref="IServerOrchestrator"/>'s profiles use it.</param>
/// <param name="Emulator">"AzerothCore", "TrinityCore", "CMaNGOS" or what the user typed.</param>
/// <param name="WorldExecutable">The world server program Trion found (full path); null when none.</param>
/// <param name="AuthExecutable">The auth server program Trion found (full path); null when none.</param>
public sealed record CustomServer(
    string  Id,
    string  Name,
    string  Folder,
    string  Emulator,
    string  Expansion,
    string? WorldExecutable,
    string? AuthExecutable);

/// <summary>What the user enters for a custom server.</summary>
/// <param name="Folder">The server's folder (with bin/ or the programs in it).</param>
/// <param name="WorldExecutable">The world program's name or a path inside <paramref name="Folder"/>; empty: Trion looks for worldserver / mangosd.</param>
/// <param name="AuthExecutable">The auth program's name or a path inside <paramref name="Folder"/>; empty: Trion looks for authserver / realmd / bnetserver.</param>
public sealed record CustomServerRequest(
    string  Name,
    string  Folder,
    string  Emulator,
    string  Expansion,
    string? WorldExecutable = null,
    string? AuthExecutable  = null);

/// <summary>What Trion finds in a folder before it is added.</summary>
/// <param name="Problems">Why its servers could not run here (a Windows build on Linux, no programs...); empty when they can.</param>
public sealed record CustomServerCheck(
    bool                  FolderExists,
    string?               WorldExecutable,
    string?               AuthExecutable,
    IReadOnlyList<string> Problems)
{
    public bool CanRun => FolderExists && Problems.Count == 0 && WorldExecutable is not null && AuthExecutable is not null;
}

/// <summary>
/// Servers the user set up themselves (their own AzerothCore, TrinityCore or CMaNGOS build), on
/// Windows and Linux. Trion looks for the programs in the folder given and keeps them with the
/// installed repacks, so <see cref="IServerOrchestrator"/> (Server Control) starts and stops them
/// like a repack's, by id; a module never hands over a program path to run. Removing one only
/// forgets it: its files stay. Actions throw <see cref="InvalidOperationException"/> with the
/// reason. SDK 2.6.
/// </summary>
public interface ICustomServers
{
    Task<IReadOnlyList<CustomServer>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Looks at <paramref name="request"/>'s folder: which programs Trion would start, and what stands in the way.</summary>
    Task<CustomServerCheck> CheckAsync(CustomServerRequest request, CancellationToken ct = default);

    /// <summary>Adds a server; refused when <see cref="CheckAsync"/> finds a problem or the name is taken.</summary>
    Task<CustomServer> AddAsync(CustomServerRequest request, CancellationToken ct = default);

    /// <summary>Changes a server (stopped first when its programs change).</summary>
    Task<CustomServer> UpdateAsync(string id, CustomServerRequest request, CancellationToken ct = default);

    /// <summary>Stops its servers and forgets it. Its files are kept.</summary>
    Task RemoveAsync(string id, CancellationToken ct = default);
}
