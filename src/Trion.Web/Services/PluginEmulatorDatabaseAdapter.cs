using Trion.Core.Database.Accounts;
using Trion.Plugins.Sdk.Database;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the shared <see cref="EmulatorAuthDatabase"/> to plugins through the
/// stable <see cref="IEmulatorDatabase"/> contract, resolving the connection from
/// <see cref="EmulatorDbSettingsStore"/> on every call so saved changes apply immediately.
/// </summary>
public sealed class PluginEmulatorDatabaseAdapter : IEmulatorDatabase
{
    private const string NotConfigured = "The emulator database connection has not been configured yet.";

    private readonly EmulatorDbSettingsStore _store;
    private readonly EmulatorAuthDatabase    _db;

    public PluginEmulatorDatabaseAdapter(EmulatorDbSettingsStore store, EmulatorAuthDatabase db)
    {
        _store = store;
        _db    = db;
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default) =>
        await _store.GetAsync(ct) is not null;

    public Task<EmulatorDbSettings?> GetSettingsAsync(CancellationToken ct = default) => _store.GetAsync(ct);

    public Task SaveSettingsAsync(EmulatorDbSettings settings, CancellationToken ct = default) =>
        _store.SaveAsync(settings, ct);

    public async Task<DbConnectionTest> TestConnectionAsync(EmulatorDbSettings? settings = null, CancellationToken ct = default) =>
        await _store.ResolveAsync(settings, ct) is { } conn
            ? await _db.TestConnectionAsync(conn, ct)
            : new DbConnectionTest(false, NotConfigured, TimeSpan.Zero);

    public async Task<IReadOnlyList<RealmInfo>> GetRealmsAsync(CancellationToken ct = default) =>
        await _db.GetRealmsAsync(await RequireAsync(ct), ct);

    public Task<DbResult> CreateRealmAsync(RealmInfo realm, CancellationToken ct = default) =>
        RunAsync(c => _db.CreateRealmAsync(c, realm, ct), ct);

    public Task<DbResult> SaveRealmAsync(RealmInfo realm, CancellationToken ct = default) =>
        RunAsync(c => _db.SaveRealmAsync(c, realm, ct), ct);

    public Task<DbResult> DeleteRealmAsync(int realmId, CancellationToken ct = default) =>
        RunAsync(c => _db.DeleteRealmAsync(c, realmId, ct), ct);

    public Task<DbResult> UpdateRealmAddressAsync(int realmId, string address, CancellationToken ct = default) =>
        RunAsync(c => _db.UpdateRealmAddressAsync(c, realmId, address, ct), ct);

    public Task<DbResult> CreateAccountAsync(
        string username, string password, string email, int expansion, CancellationToken ct = default) =>
        RunAsync(c => _db.CreateAccountAsync(c, username, password, email, expansion, ct), ct);

    public Task<DbResult> SetGmLevelAsync(string username, int gmLevel, CancellationToken ct = default) =>
        RunAsync(c => _db.SetGmLevelAsync(c, username, gmLevel, ct), ct);

    public Task<DbResult> ChangePasswordAsync(string username, string newPassword, CancellationToken ct = default) =>
        RunAsync(c => _db.ChangePasswordAsync(c, username, newPassword, ct), ct);

    private async Task<AuthDbConnection> RequireAsync(CancellationToken ct) =>
        await _store.ResolveAsync(null, ct) ?? throw new InvalidOperationException(NotConfigured);

    private async Task<DbResult> RunAsync(Func<AuthDbConnection, Task<DbResult>> op, CancellationToken ct) =>
        await _store.ResolveAsync(null, ct) is { } conn ? await op(conn) : DbResult.Fail(NotConfigured);
}
