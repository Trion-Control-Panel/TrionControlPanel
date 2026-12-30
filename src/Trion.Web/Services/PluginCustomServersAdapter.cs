using Trion.Core.Services.Orchestration;
using Trion.Core.Services.Repack;
using Trion.Plugins.Sdk.Orchestration;

namespace Trion.Web.Services;

/// <summary>
/// Exposes <see cref="CustomServerService"/> to modules (the Custom Servers module) through
/// <see cref="ICustomServers"/>. The programs are always the ones the host found in the folder;
/// Server Control then starts them through <see cref="PluginServerOrchestratorAdapter"/> by id.
/// </summary>
public sealed class PluginCustomServersAdapter : ICustomServers
{
    private readonly CustomServerService _inner;

    public PluginCustomServersAdapter(CustomServerService inner) => _inner = inner;

    public async Task<IReadOnlyList<CustomServer>> GetAllAsync(CancellationToken ct = default) =>
        [.. (await _inner.GetAllAsync(ct)).Select(Map)];

    public Task<CustomServerCheck> CheckAsync(CustomServerRequest request, CancellationToken ct = default)
    {
        var f = CustomServerService.Check(Input(request));
        return Task.FromResult(new CustomServerCheck(f.FolderExists, f.World, f.Auth, f.Problems));
    }

    public async Task<CustomServer> AddAsync(CustomServerRequest request, CancellationToken ct = default) =>
        Map(await _inner.AddAsync(Input(request), ct));

    public async Task<CustomServer> UpdateAsync(string id, CustomServerRequest request, CancellationToken ct = default) =>
        Map(await _inner.UpdateAsync(id, Input(request), ct));

    public Task RemoveAsync(string id, CancellationToken ct = default) => _inner.RemoveAsync(id, ct);

    private static CustomServerInput Input(CustomServerRequest r) =>
        new(r.Name ?? "", r.Folder ?? "", r.Emulator ?? "", r.Expansion ?? "", r.WorldExecutable, r.AuthExecutable);

    private static CustomServer Map(InstalledRepack r) =>
        new(r.Slug, r.Name, r.InstallDirectory, r.EmulatorName, r.Expansion, r.WorldExecutable, r.AuthExecutable);
}
