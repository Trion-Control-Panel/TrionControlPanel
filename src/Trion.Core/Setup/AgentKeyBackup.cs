using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Setup;

/// <summary>
/// Backup copy of the Trion.Web ↔ Trion.Agent HMAC key, used to recreate
/// agent-secrets.json if it is deleted. Kept in <see cref="ISecretStore"/>
/// (DPAPI on Windows), never in the settings database: anyone holding the key
/// can sign Agent commands.
/// </summary>
public static class AgentKeyBackup
{
    private const string SecretName = "agent_hmac_key";

    /// <summary>
    /// The backed-up key, or null. Older versions kept it in plain text in the settings
    /// database under <see cref="SetupKeys.AgentHmacKey"/>; such a copy is moved into the
    /// secret store and deleted from settings.
    /// </summary>
    public static async Task<string?> GetAsync(ISettingsRepository settings, ISecretStore secrets, CancellationToken ct = default)
    {
        var key = secrets.GetSecret(SecretName);
        if (!string.IsNullOrWhiteSpace(key)) return key;

        var legacy = await settings.GetAsync<string>(SetupKeys.AgentHmacKey, ct);
        if (string.IsNullOrWhiteSpace(legacy)) return null;

        secrets.SetSecret(SecretName, legacy);
        await settings.DeleteAsync(SetupKeys.AgentHmacKey, ct);
        return legacy;
    }

    public static void Set(ISecretStore secrets, string key) => secrets.SetSecret(SecretName, key);
}
