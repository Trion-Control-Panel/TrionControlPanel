using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Services.Repack;

/// <summary>
/// One repack installed on this machine by <see cref="RepackInstaller"/>, or (Custom) a server the
/// user set up themselves and added in the Custom Servers module
/// (<see cref="Orchestration.CustomServerService"/>): Server Control starts both alike; the Repacks
/// module lists, updates and uninstalls only repacks. Built: a repack the Repack Builder compiled on
/// this server (<see cref="LinuxRepackBuilder"/>; also Custom, but not listed by Custom Servers).
/// </summary>
public sealed record InstalledRepack(
    string         Slug,
    string         EmulatorId,
    string         Name,
    string         EmulatorName,
    string         Expansion,
    string         Version,
    string         AccessType,
    string         InstallDirectory,
    string?        WorldExecutable,
    string?        AuthExecutable,
    DateTimeOffset InstalledAt,
    bool           Custom = false,
    bool           Built  = false);

/// <summary>
/// Persisted list of installed repacks (one per slug). This is the host-side
/// source of truth for which server executables may be started -- plugins can
/// only refer to them by id, never supply a path.
/// </summary>
public sealed class InstalledRepackStore
{
    private const string Key = "repack:installed";

    private readonly ISettingsRepository _settings;
    private readonly SemaphoreSlim       _gate = new(1, 1);

    public InstalledRepackStore(ISettingsRepository settings) => _settings = settings;

    public async Task<IReadOnlyList<InstalledRepack>> GetAllAsync(CancellationToken ct = default) =>
        await _settings.GetAsync<List<InstalledRepack>>(Key, ct) ?? [];

    public async Task<InstalledRepack?> GetAsync(string slug, CancellationToken ct = default) =>
        (await GetAllAsync(ct)).FirstOrDefault(r => r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));

    public Task UpsertAsync(InstalledRepack repack, CancellationToken ct = default) =>
        UpdateAsync(list =>
        {
            list.RemoveAll(r => r.Slug.Equals(repack.Slug, StringComparison.OrdinalIgnoreCase));
            list.Add(repack);
        }, ct);

    public Task RemoveAsync(string slug, CancellationToken ct = default) =>
        UpdateAsync(list => list.RemoveAll(r => r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase)), ct);

    private async Task UpdateAsync(Action<List<InstalledRepack>> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = await _settings.GetAsync<List<InstalledRepack>>(Key, ct) ?? [];
            change(list);
            await _settings.SetAsync(Key, list.OrderBy(r => r.Name).ToList(), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Locates a server executable in <paramref name="installDirectory"/> or one level of
    /// subdirectories (bin/, ...). The catalog-relative <paramref name="hint"/> is tried first,
    /// then each fallback name with and without ".exe". Ported from Trion.Desktop's EmulatorCardViewModel.
    /// </summary>
    public static string? FindExecutable(string installDirectory, string? hint, IEnumerable<string> fallbackNames)
    {
        if (!Directory.Exists(installDirectory)) return null;

        var root = Path.GetFullPath(installDirectory) + Path.DirectorySeparatorChar;
        if (!string.IsNullOrWhiteSpace(hint))
        {
            foreach (var candidate in ExecutableNames(hint))
            {
                var full = Path.GetFullPath(Path.Combine(installDirectory, candidate));
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    return full;
            }
        }

        IEnumerable<string> dirs = [installDirectory, .. Directory.GetDirectories(installDirectory)];
        foreach (var dir in dirs)
            foreach (var name in fallbackNames.SelectMany(ExecutableNames))
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) return Path.GetFullPath(path);
            }

        return null;
    }

    public static readonly string[] WorldFallbacks = ["worldserver", "world", "mangosd"];
    public static readonly string[] AuthFallbacks  = ["authserver", "realmd", "bnetserver", "logonserver", "logon"];   // logon, world: AscEmu

    private static IEnumerable<string> ExecutableNames(string name)
    {
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        // Windows builds ship ".exe"; Linux builds the bare name. A .exe cannot run on Linux, so
        // there a Windows build has no servers (RepackInstaller says so) instead of failing at Start.
        return OperatingSystem.IsWindows() ? [bare + ".exe", bare] : [bare];
    }
}
