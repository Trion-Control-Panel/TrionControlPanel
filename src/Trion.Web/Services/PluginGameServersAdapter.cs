using Trion.Core.Abstractions.Settings;
using Trion.Core.Services.Repack;
using Trion.Core.Setup;
using Trion.Plugins.Sdk.Game;

namespace Trion.Web.Services;

/// <summary>
/// What Trion knows about the game servers on this machine, for modules (the SDK's <see cref="IGameServers"/>):
/// the installed repacks, added and built servers with their folders, and Trion's own MySQL login. Everything
/// about the servers' databases is the Database Access module's.
/// </summary>
public sealed class PluginGameServersAdapter(InstalledRepackStore repacks, ISettingsRepository settings) : IGameServers
{
    public async Task<IReadOnlyList<GameServerInfo>> GetAsync(CancellationToken ct = default) =>
        [.. (await repacks.GetAllAsync(ct)).Select(Map)];

    public async Task<GameServerInfo?> FindAsync(string slug, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(slug) ? null : await repacks.GetAsync(slug, ct) is { } r ? Map(r) : null;

    public async Task<LocalMySqlLogin> GetMySqlAdminAsync(CancellationToken ct = default)
    {
        var (user, password) = await LocalMySql.AdminLoginAsync(settings, ct);
        return new LocalMySqlLogin("127.0.0.1", LocalMySql.KnownPort ?? 3306, user, password);
    }

    private static GameServerInfo Map(InstalledRepack r) =>
        new(r.Slug, r.Name, r.EmulatorName, r.EmulatorId, r.Expansion, r.InstallDirectory);
}
