using MySqlConnector;
using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Setup;

/// <summary>
/// Where this machine's MySQL listens, as far as Trion knows it. A repack's package names the port of the machine
/// that built it (3306); the MySQL here may listen elsewhere ("A server I already have" on 3308, say), and the
/// repack's databases and its servers must use that one.
/// </summary>
public static class LocalMySql
{
    /// <summary>
    /// The port of the MySQL Trion keeps its settings in, when that server is on this machine; null when Trion
    /// does not know (settings in SQLite, or a MySQL elsewhere).
    /// </summary>
    public static int? KnownPort => Local() is { } c ? (int)c.Port : null;

    /// <summary>
    /// The login the owner gave in setup for a MySQL of their own on this machine ("A server I already have"):
    /// the one Trion's settings connection uses. Null when Trion installed its MySQL itself (that connection is
    /// then Trion's own user, with rights on its database only) or keeps its settings elsewhere.
    /// </summary>
    public static (string User, string Password)? SetupLogin =>
        Local() is { } c && !string.IsNullOrWhiteSpace(c.UserID) && c.UserID != SettingsStorage.UserName
            ? (c.UserID, c.Password ?? "")
            : null;

    /// <summary>
    /// The login Trion creates databases and users with (the repacks'): the admin login it stored
    /// (mysql:admin_user / mysql:admin_password), else the one the owner gave in setup, else root without a password.
    /// </summary>
    public static async Task<(string User, string Password)> AdminLoginAsync(ISettingsRepository settings, CancellationToken ct = default)
    {
        var user = await settings.GetAsync<string>("mysql:admin_user", ct);
        var pass = await settings.GetAsync<string>("mysql:admin_password", ct);
        if (!string.IsNullOrEmpty(pass)) return (string.IsNullOrWhiteSpace(user) ? "root" : user, pass);
        return SetupLogin ?? (string.IsNullOrWhiteSpace(user) ? "root" : user, "");
    }

    // The settings connection, when it is a MySQL on this machine
    private static MySqlConnectionStringBuilder? Local()
    {
        try
        {
            var config = SettingsStorage.Read();
            if (!config.IsMySql) return null;
            var connection = new MySqlConnectionStringBuilder(config.ConnectionString);
            return connection.Server.Trim().ToLowerInvariant() is "127.0.0.1" or "localhost" or "::1" && connection.Port is > 0 and <= 65535
                ? connection
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
