using System.Security.Cryptography;
using System.Text;
using Trion.Core.Abstractions.Services;
using Trion.Core.Services.Repack;

namespace Trion.Core.Services.Orchestration;

/// <summary>A server folder as the user describes it (see Trion.Plugins.Sdk's CustomServerRequest).</summary>
public sealed record CustomServerInput(string Name, string Folder, string Emulator, string Expansion,
                                       string? WorldExecutable = null, string? AuthExecutable = null);

/// <summary>What <see cref="CustomServerService.Check"/> found in a folder.</summary>
public sealed record CustomServerFindings(bool FolderExists, string? World, string? Auth, IReadOnlyList<string> Problems);

/// <summary>
/// Servers the user set up themselves, kept in <see cref="InstalledRepackStore"/> as repacks with
/// <see cref="InstalledRepack.Custom"/> set, so <see cref="ServerProfileRegistry"/> makes startable
/// profiles of them like of any repack. The programs are found here, in the folder the user gave
/// (the same search as for repacks), never taken from the caller. Removing one forgets it; its
/// files are never touched.
/// </summary>
public sealed class CustomServerService
{
    public const string IdPrefix = "custom-";

    /// <summary>The server programs Trion Agent may start (its CommandAllowlist), without ".exe".</summary>
    public static readonly string[] StartableNames = ["worldserver", "mangosd", "world", "authserver", "realmd", "bnetserver", "logon"];

    private readonly InstalledRepackStore  _store;
    private readonly IEmulatorOrchestrator _orchestrator;

    public CustomServerService(InstalledRepackStore store, IEmulatorOrchestrator orchestrator)
    {
        _store        = store;
        _orchestrator = orchestrator;
    }

    public async Task<IReadOnlyList<InstalledRepack>> GetAllAsync(CancellationToken ct = default) =>
        [.. (await _store.GetAllAsync(ct)).Where(r => r.Custom && !r.Built)];   // built ones belong to the Repack Builder

    /// <summary>The programs Trion would start from <paramref name="input"/>'s folder, and what stands in the way.</summary>
    public static CustomServerFindings Check(CustomServerInput input)
    {
        var problems = new List<string>();
        var folder   = input.Folder?.Trim() ?? "";
        if (folder.Length == 0 || !Path.IsPathRooted(folder))
            return new(false, null, null, ["Enter the full path of the server's folder."]);
        if (!Directory.Exists(folder))
            return new(false, null, null, [$"{folder} does not exist, or Trion may not read it."]);

        var world = InstalledRepackStore.FindExecutable(folder, Blank(input.WorldExecutable), InstalledRepackStore.WorldFallbacks);
        var auth  = InstalledRepackStore.FindExecutable(folder, Blank(input.AuthExecutable), InstalledRepackStore.AuthFallbacks);

        if (world is null) problems.Add(Missing("world server", input.WorldExecutable, "worldserver, mangosd or world", folder));
        if (auth is null)  problems.Add(Missing("auth server", input.AuthExecutable, "authserver, realmd, bnetserver or logon", folder));
        if (!OperatingSystem.IsWindows() && (world is null || auth is null) && RepackInstaller.IsWindowsBuild(folder))
            problems.Add("This folder holds a Windows build (.exe): it cannot run on Linux. Build the server for Linux.");

        foreach (var exe in new[] { world, auth }.OfType<string>())
        {
            // Trion Agent starts only these names (its allowlist), and on Linux only Linux programs
            var bare = Path.GetFileNameWithoutExtension(exe);
            if (!StartableNames.Contains(bare, StringComparer.OrdinalIgnoreCase))
                problems.Add($"Trion starts only programs named {string.Join(", ", StartableNames)}; rename {Path.GetFileName(exe)} or pick another.");
            else if (!OperatingSystem.IsWindows() && !IsLinuxProgram(exe))
                problems.Add($"{Path.GetFileName(exe)} is not a Linux program.");
        }

        return new(true, world, auth, problems);
    }

    public async Task<InstalledRepack> AddAsync(CustomServerInput input, CancellationToken ct = default)
    {
        var name = Validate(input);
        var all  = await _store.GetAllAsync(ct);
        if (all.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A server or repack named '{name}' already exists.");

        var found  = Usable(input);
        var server = Record(IdFor(name, input.Folder), input, name, found, DateTimeOffset.UtcNow);
        await _store.UpsertAsync(server, ct);
        return server;
    }

    public async Task<InstalledRepack> UpdateAsync(string id, CustomServerInput input, CancellationToken ct = default)
    {
        var old  = await RequireAsync(id, ct);
        var name = Validate(input);
        if ((await _store.GetAllAsync(ct)).Any(r => r.Slug != id && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A server or repack named '{name}' already exists.");

        var found  = Usable(input);
        var server = Record(id, input, name, found, old.InstalledAt);
        if (server.WorldExecutable != old.WorldExecutable || server.AuthExecutable != old.AuthExecutable)
            await StopAsync(id, ct);   // a running process would no longer match its profile
        await _store.UpsertAsync(server, ct);
        return server;
    }

    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        await RequireAsync(id, ct);
        await StopAsync(id, ct);
        await _store.RemoveAsync(id, ct);
    }

    // -- Helpers ----------------------------------------------------------------------------

    /// <summary>"custom-my-realm-1a2b3c": the name, made safe, and a hash of the folder.</summary>
    public static string IdFor(string name, string folder)
    {
        var safe = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())
                       .Trim('-');
        while (safe.Contains("--")) safe = safe.Replace("--", "-");
        if (safe.Length > 32) safe = safe[..32].Trim('-');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..6];
        return $"{IdPrefix}{(safe.Length == 0 ? "server" : safe)}-{hash}";
    }

    private async Task<InstalledRepack> RequireAsync(string id, CancellationToken ct) =>
        (await _store.GetAsync(id, ct)) is { Custom: true, Built: false } r ? r
        : throw new InvalidOperationException($"No custom server '{id}'.");

    private async Task StopAsync(string id, CancellationToken ct)
    {
        foreach (var role in new[] { ServerRole.World, ServerRole.Auth })
            await _orchestrator.StopAsync(ServerProfileRegistry.IdFor(id, role), ct);
    }

    private static string Validate(CustomServerInput input)
    {
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > 60)
            throw new InvalidOperationException("Give the server a name (up to 60 characters).");
        return name;
    }

    private static CustomServerFindings Usable(CustomServerInput input)
    {
        var found = Check(input);
        if (found.Problems.Count > 0) throw new InvalidOperationException(string.Join(" ", found.Problems));
        return found;
    }

    private static InstalledRepack Record(string id, CustomServerInput input, string name, CustomServerFindings found,
                                          DateTimeOffset installedAt) => new(
        Slug:             id,
        EmulatorId:       input.Emulator.Trim().ToLowerInvariant(),
        Name:             name,
        EmulatorName:     input.Emulator.Trim(),
        Expansion:        input.Expansion.Trim().ToLowerInvariant(),
        Version:          "custom",
        AccessType:       "custom",
        InstallDirectory: Path.GetFullPath(input.Folder.Trim()),
        WorldExecutable:  found.World,
        AuthExecutable:   found.Auth,
        InstalledAt:      installedAt,
        Custom:           true);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Missing(string what, string? given, string looked, string folder) =>
        string.IsNullOrWhiteSpace(given)
            ? $"No {what} found in {folder} or one folder below (looked for {looked})."
            : $"The {what} '{given.Trim()}' was not found inside {folder}.";

    // An ELF program: what Trion Agent starts on Linux (no scripts)
    private static bool IsLinuxProgram(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            var n = f.Read(head);
            return n == 4 && head.SequenceEqual("\u007fELF"u8);
        }
        catch
        {
            return false;
        }
    }
}
