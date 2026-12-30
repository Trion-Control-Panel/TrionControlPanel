using Trion.Core.Agent;
using Trion.Core.Services.Repack;
using Trion.Plugins.Sdk.Orchestration;

namespace Trion.Web.Services;

/// <summary>
/// The .conf files of an installed server for modules (the SDK's <see cref="IServerConfigs"/>, Server Control's editor).
/// A server the Server Builder built on Linux keeps them as trion-games, readable by it alone: those go through the
/// agent (<c>repack_build</c> config_*). Every other server's files are Trion's own and are read and written here.
/// Either way only a .conf (or, to read, a .conf.dist) inside the server's folder, checked by
/// <see cref="RepackBuildChecks.IsConfigPath"/>; the file before a save is kept as .conf.bak.
/// </summary>
public sealed class PluginServerConfigsAdapter(InstalledRepackStore repacks, IAgentClient agent) : IServerConfigs
{
    // The server's own folders that never hold its configuration
    private static readonly string[] Skipped = ["data", "logs", "src", "build", "sql", "Data", "Logs"];

    public async Task<IReadOnlyList<ServerConfigFile>> ListAsync(string repackSlug, CancellationToken ct = default)
    {
        var r = await FindAsync(repackSlug, ct);
        IEnumerable<(string Path, long Size)> found;
        if (ThroughAgent(r))
        {
            var resp = await AgentAsync(new RepackBuildCommand("config_list", InstallDir: r.InstallDirectory), ct);
            found = resp.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split('\t')).Where(p => p.Length == 2 && long.TryParse(p[1], out _))
                .Select(p => (p[0], long.Parse(p[1])));
        }
        else
        {
            var root = Path.GetFullPath(r.InstallDirectory);
            found = Walk(root, root, 0).ToList();
        }

        // A .conf, or a .conf.dist that has no .conf next to it (shown by its .conf name: saving creates it)
        var list  = found.Where(f => RepackBuildChecks.IsConfigPath(f.Path, allowDist: true)).ToList();
        var confs = list.Where(f => f.Path.EndsWith(".conf", StringComparison.Ordinal)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return [.. list
            .Select(f => f.Path.EndsWith(".dist", StringComparison.Ordinal)
                ? confs.Contains(f.Path[..^5]) ? null : new ServerConfigFile(f.Path[..^5], f.Size, FromDist: true)
                : new ServerConfigFile(f.Path, f.Size, FromDist: false))
            .OfType<ServerConfigFile>()
            .OrderBy(f => f.Path.Count(c => c == '/')).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<string> ReadAsync(string repackSlug, string path, CancellationToken ct = default)
    {
        Check(path);
        var r = await FindAsync(repackSlug, ct);
        if (ThroughAgent(r))
        {
            var resp = await agent.RunRepackBuildCommandAsync(new RepackBuildCommand("config_read", InstallDir: r.InstallDirectory, File: path), ct);
            if (resp is { Success: true }) return resp.Output;
            return (await AgentAsync(new RepackBuildCommand("config_read", InstallDir: r.InstallDirectory, File: path + ".dist"), ct)).Output;
        }
        var file = Resolve(r, path);
        var read = File.Exists(file) ? file : file + ".dist";
        if (!File.Exists(read)) throw new FileNotFoundException($"{path} is not there.");
        if (new FileInfo(read).Length > ServerConfigText.MaxBytes) throw new InvalidOperationException($"{path} is larger than 2 MB.");
        return await File.ReadAllTextAsync(read, ct);
    }

    public async Task SaveAsync(string repackSlug, string path, string text, CancellationToken ct = default)
    {
        Check(path);
        if (text.Length > ServerConfigText.MaxBytes || text.Contains('\0')) throw new InvalidOperationException("The text is not a configuration file.");
        var r = await FindAsync(repackSlug, ct);
        if (ThroughAgent(r))
        {
            await AgentAsync(new RepackBuildCommand("config_write", InstallDir: r.InstallDirectory, File: path, Content: text), ct);
            return;
        }
        var file = Resolve(r, path);
        if (File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
        var tmp = file + ".tmp";
        await File.WriteAllBytesAsync(tmp, ServerConfigText.Encode(text), ct);
        File.Move(tmp, file, overwrite: true);
    }

    // -- Helpers -----------------------------------------------------------------------------

    private async Task<InstalledRepack> FindAsync(string slug, CancellationToken ct) =>
        await repacks.GetAsync(slug, ct) ?? throw new InvalidOperationException("That server is not installed.");

    /// <summary>A built server on Linux, in the builder's own folder: its files are trion-games'.</summary>
    private static bool ThroughAgent(InstalledRepack r) =>
        OperatingSystem.IsLinux() && r.Built && RepackBuildChecks.IsInstallDir(r.InstallDirectory);

    private async Task<RepackBuildResponse> AgentAsync(RepackBuildCommand cmd, CancellationToken ct)
    {
        var resp = await agent.RunRepackBuildCommandAsync(cmd, ct)
            ?? throw new InvalidOperationException("Trion Agent is not running: sudo systemctl start trion-agent");
        return resp.Success ? resp : throw new InvalidOperationException(resp.Output);
    }

    private static void Check(string path)
    {
        if (!RepackBuildChecks.IsConfigPath(path)) throw new ArgumentException("Not a configuration file of this server.");
    }

    /// <summary>The file's full path, refused when it (or a link on the way) leads out of the server's folder.</summary>
    private static string Resolve(InstalledRepack r, string path)
    {
        var root = Path.GetFullPath(r.InstallDirectory);
        var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        var real = new FileInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
        var rootSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootSep, cmp) || !Path.GetFullPath(real).StartsWith(rootSep, cmp))
            throw new ArgumentException("Not a configuration file of this server.");
        return full;
    }

    private static IEnumerable<(string Path, long Size)> Walk(string root, string dir, int depth)
    {
        IEnumerable<string> files = [], dirs = [];
        try
        {
            files = Directory.EnumerateFiles(dir);
            dirs  = depth < 4 ? Directory.EnumerateDirectories(dir) : [];
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        foreach (var f in files)
        {
            if (!f.EndsWith(".conf", StringComparison.Ordinal) && !f.EndsWith(".conf.dist", StringComparison.Ordinal)) continue;
            var info = new FileInfo(f);
            if (info.LinkTarget is not null) continue;
            yield return (Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'), info.Length);
        }
        foreach (var d in dirs)
        {
            if (Skipped.Contains(Path.GetFileName(d)) || new DirectoryInfo(d).LinkTarget is not null) continue;
            foreach (var x in Walk(root, d, depth + 1)) yield return x;
        }
    }
}
