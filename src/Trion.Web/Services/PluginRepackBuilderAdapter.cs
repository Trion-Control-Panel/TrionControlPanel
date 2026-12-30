using Trion.Core.Services.Repack;
using Trion.Plugins.Sdk.Repack;

namespace Trion.Web.Services;

/// <summary>
/// Exposes <see cref="LinuxRepackBuilder"/> to the Repack Builder module through
/// <see cref="IRepackBuilder"/>: the core types, Phoenix's suggestions, the build tools and the user's servers.
/// </summary>
public sealed class PluginRepackBuilderAdapter : IRepackBuilder
{
    private readonly LinuxRepackBuilder _inner;
    private readonly ClientLibrary      _clients;

    public PluginRepackBuilderAdapter(LinuxRepackBuilder inner, ClientLibrary clients)
    {
        _inner   = inner;
        _clients = clients;
    }

    public bool IsSupported => LinuxRepackBuilder.IsSupported;

    public async Task<BuilderCatalog> GetCatalogAsync(CancellationToken ct = default)
    {
        var c = await _inner.GetCatalogAsync(ct);
        return new BuilderCatalog(c.Allowed, c.Tier, c.Message,
            [.. LinuxRepackBuilder.Kinds.Select(k => new BuilderKind(k.Key, k.Name, k.TakesModules, k.NeedsClient, k.TakesDbRepo, k.Note,
                [.. k.Options.Select(o => new BuilderOption(o.Name, o.Label, o.Description, o.Type, o.Default, o.Values))]))],
            [.. c.Presets.Select(p => new BuilderPreset(p.Slug, p.Name, p.Kind, p.Expansion, p.RepoUrl, p.Branch, p.DbRepoUrl,
                p.Description ?? ""))]);
    }

    public async Task<BuildTools> GetToolsAsync(CancellationToken ct = default) => Map(await _inner.GetToolsAsync(ct));

    public async Task<BuildTools> InstallToolsAsync(CancellationToken ct = default) => Map(await _inner.InstallToolsAsync(ct));

    public async Task<IReadOnlyList<BuildServer>> GetServersAsync(CancellationToken ct = default)
    {
        await _inner.TickAsync(ct);   // the running build's end, and the queue
        var result = new List<BuildServer>();
        foreach (var s in await _inner.GetServersAsync(ct))
        {
            int? percent = null;
            if (s.State == "building") percent = (await _inner.GetLiveAsync(s.Id, ct)).Percent;
            result.Add(Map(s, percent));
        }
        return result;
    }

    public async Task<BuildServer> SaveServerAsync(string? id, BuildServerConfig c, CancellationToken ct = default) =>
        Map(await _inner.SaveAsync(id, new LinuxRepackBuilder.ServerInput(c.Name, c.Kind, c.RepoUrl, c.Branch, c.Expansion,
            [.. c.Modules.Select(m => new LinuxRepackBuilder.ModuleSource(m.Name.Trim(), m.RepoUrl.Trim()))],
            c.DbRepoUrl, c.ClientPath, c.CmakeOptions, c.DataZip, c.SqlImports, c.ConfigValues), ct), null);

    public async Task<BuildServer> BuildAsync(string id, CancellationToken ct = default) => Map(await _inner.BuildAsync(id, ct), null);

    public Task<string> GetLogAsync(string id, CancellationToken ct = default) => _inner.GetLogAsync(id, ct);

    public Task CancelAsync(string id, CancellationToken ct = default) => _inner.CancelAsync(id, ct);

    public Task RemoveAsync(string id, CancellationToken ct = default) => _inner.RemoveAsync(id, ct);

    public Task<IReadOnlyList<UploadedClient>> GetClientsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UploadedClient>>([.. _clients.GetClients().Select(Map)]);

    public async Task<UploadedClient> ImportClientAsync(string uploadId, string name, CancellationToken ct = default) =>
        Map(await _clients.ImportClientAsync(uploadId, name, ct));

    public Task RemoveClientAsync(string name, CancellationToken ct = default)
    {
        _clients.RemoveClient(name);
        return Task.CompletedTask;
    }

    public Task<string> ImportDataZipAsync(string uploadId, CancellationToken ct = default) => _clients.ImportDataZipAsync(uploadId, ct);

    private static UploadedClient Map(ClientLibrary.Client c) => new(c.Name, c.Path, c.SizeBytes, c.UploadedAt);

    private static BuildTools Map((bool Supported, string Message, Trion.Core.Agent.RepackBuildPackage[] Packages) t) =>
        new(t.Supported, t.Message, [.. t.Packages.Select(p => new BuildTool(p.Name, p.Installed))]);

    private static BuildServer Map(ServerConfig s, int? percent) => new(
        s.Id,
        new BuildServerConfig(s.Name, s.Core, s.RepoUrl, s.Branch, s.Expansion,
            [.. s.Modules.Select(m => new BuildModuleSource(m.Name, m.RepoUrl))], s.DbRepoUrl, s.ClientPath, s.Options, s.DataZip,
            s.SqlImports, s.ConfigValues),
        s.Installed,
        s.State switch
        {
            "queued"    => RepackBuildState.Queued,
            "preparing" => RepackBuildState.Preparing,
            "building"  => RepackBuildState.Building,
            "succeeded" => RepackBuildState.Succeeded,
            "failed"    => RepackBuildState.Failed,
            "cancelled" => RepackBuildState.Cancelled,
            _           => RepackBuildState.Saved,
        },
        s.Step, percent, s.Updating, s.StartedAt, s.FinishedAt, s.Error, s.Warnings ?? [],
        s.Installed ? s.Slug : null, s.UpdatedAt);
}
