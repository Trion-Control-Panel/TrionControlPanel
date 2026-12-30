namespace Trion.Plugins.Sdk.Settings;

/// <summary>
/// A module's secrets (an access key, a password, a passphrase), kept by the host where it keeps its own: the
/// system's secret store (DPAPI on Windows, a file only Trion reads on Linux), never in the settings database.
/// Host-provided; SDK 2.14. A key is lower-case letters, digits and "_" (60 at most) and should start with the
/// module's slug ("backup_passphrase").
/// </summary>
public interface IPluginSecrets
{
    /// <summary>The secret, or null when none is stored under that key.</summary>
    string? Get(string key);

    /// <summary>Stores the secret; null or empty removes it.</summary>
    void Set(string key, string? value);
}
