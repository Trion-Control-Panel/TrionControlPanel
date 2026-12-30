using Trion.Core.Abstractions.Settings;
using Trion.Plugins.Sdk.Database;

namespace Trion.Core.Database.Accounts;

/// <summary>
/// Persists the emulator auth-database connection for Trion.Web: everything but
/// the password goes in <see cref="ISettingsRepository"/>, the password in the
/// platform <see cref="ISecretStore"/> (DPAPI on Windows, file-based on Linux).
/// </summary>
public sealed class EmulatorDbSettingsStore
{
    private const string SettingsKey = "emulator_db:settings";
    private const string PasswordKey = "emulator_db_password";

    private readonly ISettingsRepository _settings;
    private readonly ISecretStore        _secrets;

    public EmulatorDbSettingsStore(ISettingsRepository settings, ISecretStore secrets)
    {
        _settings = settings;
        _secrets  = secrets;
    }

    /// <summary>Stored settings with the password stripped, or null when never saved.</summary>
    public async Task<EmulatorDbSettings?> GetAsync(CancellationToken ct = default)
    {
        var stored = await _settings.GetAsync<EmulatorDbSettings>(SettingsKey, ct);
        return stored is null ? null : stored with { Password = null };
    }

    /// <summary>A null <see cref="EmulatorDbSettings.Password"/> keeps the stored password.</summary>
    public async Task SaveAsync(EmulatorDbSettings value, CancellationToken ct = default)
    {
        await _settings.SetAsync(SettingsKey, value with { Password = null }, ct);
        if (value.Password is not null)
            _secrets.SetSecret(PasswordKey, value.Password);
    }

    /// <summary>
    /// Resolves <paramref name="value"/> (or the saved settings when null) into a full
    /// connection, filling a null password from the secret store. Null when unconfigured.
    /// </summary>
    public async Task<AuthDbConnection?> ResolveAsync(EmulatorDbSettings? value = null, CancellationToken ct = default)
    {
        value ??= await GetAsync(ct);
        if (value is null) return null;

        return new AuthDbConnection(
            value.Host,
            value.Port,
            value.User,
            value.Password ?? _secrets.GetSecret(PasswordKey) ?? string.Empty,
            value.AuthDatabase,
            AuthDbConnection.Layout(value.Schema),
            value.Schema == AuthSchema.TrinityCore);
    }
}
