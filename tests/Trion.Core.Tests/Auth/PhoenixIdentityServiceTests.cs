using Microsoft.Data.Sqlite;
using Trion.Core.Auth;
using Trion.Core.Settings;
using Trion.Core.Setup;

namespace Trion.Core.Tests.Auth;

public sealed class PhoenixIdentityServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection    _conn;
    private readonly SettingsRepository  _settings;
    private readonly InMemorySecretStore _secrets = new();

    public PhoenixIdentityServiceTests()
    {
        var dbName = Guid.NewGuid().ToString("N");
        _conn     = new SqliteConnection($"Data Source={dbName};Mode=Memory;Cache=Shared");
        _conn.Open();
        _settings = new SettingsRepository($"{dbName};Mode=Memory;Cache=Shared");
    }

    public Task InitializeAsync() => SettingsMigrations.RunAsync(_conn);
    public async Task DisposeAsync() => await _conn.DisposeAsync();

    private PhoenixIdentityService CreateSut() => new(_settings, _secrets, TestLogger.Instance);

    [Fact]
    public async Task SetAccountKey_StoresKeyInSecretStore_NotInSettings()
    {
        var sut = CreateSut();

        await sut.SetAccountKeyAsync("key-123", "legend");

        Assert.Equal("key-123", await sut.GetActiveKeyAsync());
        Assert.Equal("legend",  await sut.GetActiveTierAsync());
        Assert.Null(await _settings.GetAsync<string>(SetupKeys.PhoenixApiKey));
    }

    [Fact]
    public async Task LegacyPlainTextKey_IsMovedIntoSecretStore_OnFirstRead()
    {
        await _settings.SetAsync(SetupKeys.PhoenixApiKey, "old-key");
        var sut = CreateSut();

        Assert.Equal("old-key", await sut.GetActiveKeyAsync());
        Assert.Equal("old-key", _secrets.GetSecret("phoenix_api_key"));
        Assert.Null(await _settings.GetAsync<string>(SetupKeys.PhoenixApiKey));
    }

    [Fact]
    public async Task A_stored_guest_key_is_reused_after_a_restart_without_asking_Phoenix()
    {
        _secrets.SetSecret("phoenix_guest_key", "phg_stored");
        var sut = CreateSut();   // a new process: nothing in memory

        Assert.Equal((true, (string?)null), await sut.AcquireGuestKeyAsync());
        Assert.Equal("phg_stored", await sut.GetActiveKeyAsync());
        Assert.Equal("free", await sut.GetActiveTierAsync());
    }

    [Fact]
    public async Task A_guest_key_Phoenix_refused_is_forgotten()
    {
        _secrets.SetSecret("phoenix_guest_key", "phg_expired");
        var sut = CreateSut();
        Assert.Equal("phg_expired", await sut.GetActiveKeyAsync());

        await sut.ForgetGuestKeyAsync();

        Assert.Null(_secrets.GetSecret("phoenix_guest_key"));
    }

    [Fact]
    public async Task A_linked_account_wins_over_a_stored_guest_key()
    {
        _secrets.SetSecret("phoenix_guest_key", "phg_stored");
        var sut = CreateSut();
        await sut.SetAccountKeyAsync("phd_device", "legend");

        Assert.Equal("phd_device", await sut.GetActiveKeyAsync());
    }
}
