using Microsoft.Data.Sqlite;
using Trion.Core.Settings;
using Trion.Core.Setup;

namespace Trion.Core.Tests.Auth;

public sealed class AgentKeyBackupTests : IAsyncLifetime
{
    private readonly SqliteConnection    _conn;
    private readonly SettingsRepository  _settings;
    private readonly InMemorySecretStore _secrets = new();

    public AgentKeyBackupTests()
    {
        var dbName = Guid.NewGuid().ToString("N");
        _conn     = new SqliteConnection($"Data Source={dbName};Mode=Memory;Cache=Shared");
        _conn.Open();
        _settings = new SettingsRepository($"{dbName};Mode=Memory;Cache=Shared");
    }

    public Task InitializeAsync() => SettingsMigrations.RunAsync(_conn);
    public async Task DisposeAsync() => await _conn.DisposeAsync();

    [Fact]
    public async Task Set_StoresKeyInSecretStore_NotInSettings()
    {
        AgentKeyBackup.Set(_secrets, "hmac-1");

        Assert.Equal("hmac-1", await AgentKeyBackup.GetAsync(_settings, _secrets));
        Assert.Null(await _settings.GetAsync<string>(SetupKeys.AgentHmacKey));
    }

    [Fact]
    public async Task LegacyPlainTextKey_IsMovedIntoSecretStore()
    {
        await _settings.SetAsync(SetupKeys.AgentHmacKey, "old-hmac");

        Assert.Equal("old-hmac", await AgentKeyBackup.GetAsync(_settings, _secrets));
        Assert.Null(await _settings.GetAsync<string>(SetupKeys.AgentHmacKey));
        Assert.Equal("old-hmac", await AgentKeyBackup.GetAsync(_settings, _secrets));
    }

    [Fact]
    public async Task NoKey_ReturnsNull()
        => Assert.Null(await AgentKeyBackup.GetAsync(_settings, _secrets));
}
