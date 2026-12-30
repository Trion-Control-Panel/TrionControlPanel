using MySqlConnector;
using Trion.Core.Agent;
using Trion.Core.Auth;
using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Network;
using Trion.Plugins.Sdk.Security;

namespace Trion.Web.Services;

/// <summary>
/// The Fail2ban module's <see cref="IFail2ban"/>: fail2ban through Trion Agent (as root; see
/// Trion.Agent's Fail2banHandler). Fills in what a module cannot know: sshd's and Trion's ports
/// (from <see cref="IFirewall"/>), nginx's ports, and where Trion writes failed sign-ins
/// (<see cref="SignInGuard"/>'s signin.log, which the "trion-signin" jail reads). Linux only.
/// For the MySQL jail it also makes MySQL log failed logins (SET PERSIST log_error_verbosity = 3,
/// as root with the password Trion keeps for its MySQL): MySQL 8 does not log them by default.
/// </summary>
public sealed class PluginFail2banAdapter(
    IAgentClient            agent,
    IFirewall               firewall,
    IInfrastructureServices infra,
    IInfraSettings          infraSettings,
    SignInGuard             guard) : IFail2ban
{
    public bool IsSupported => OperatingSystem.IsLinux();

    public async Task<Fail2banState> GetStateAsync(CancellationToken ct = default) =>
        ToState((await SendAsync(new Fail2banCommand("status"), ct)).Status);

    public Task InstallAsync(CancellationToken ct = default) => SendAsync(new Fail2banCommand("install"), ct);
    public Task StartAsync(CancellationToken ct = default)   => SendAsync(new Fail2banCommand("start"), ct);
    public Task StopAsync(CancellationToken ct = default)    => SendAsync(new Fail2banCommand("stop"), ct);
    public Task RestartAsync(CancellationToken ct = default) => SendAsync(new Fail2banCommand("restart"), ct);

    public async Task<string?> ConfigureAsync(IReadOnlyCollection<string> jails, Fail2banSettings settings, CancellationToken ct = default)
    {
        var available = (await GetStateAsync(ct)).Available;
        // The scanners mode belongs to the SSH jail
        string[] on  = [.. Fail2banJails.All.Where(j => jails.Contains(j) && available.Contains(j)
                                                     && (j != Fail2banJails.SshScanners || jails.Contains(Fail2banJails.Ssh)))];
        string[] off = [.. Fail2banJails.All.Where(j => !on.Contains(j) && available.Contains(j))];

        // fail2ban refuses a jail whose log is missing: Trion's exists before the first failure
        if (on.Contains(Fail2banJails.Trion)) guard.EnsureLogFile();

        var config = new Fail2banConfig(on, off,
            settings.BanTimeMinutes, settings.FindTimeMinutes, settings.MaxRetry, settings.TrustLocal,
            [.. (settings.IgnoreIps ?? []).Select(ip => ip.Trim()).Where(ip => ip.Length > 0).Distinct()],
            [.. firewall.SshPorts], [.. firewall.TrionPorts], WebPorts(), guard.LogPath, DbPorts());
        await SendAsync(new Fail2banCommand("configure", Config: config), ct);
        return on.Contains(Fail2banJails.MySql) ? await LogFailedMySqlLoginsAsync(ct) : null;
    }

    /// <summary>
    /// Makes MySQL write failed logins to its error log, where the MySQL jail reads them: MySQL 8 does
    /// that at log_error_verbosity 3 (the default is 2). MariaDB already does (log_warnings 2). Returns
    /// what to tell the user when it could not, else null.
    /// </summary>
    private async Task<string?> LogFailedMySqlLoginsAsync(CancellationToken ct)
    {
        const string manual = "MySQL does not log failed logins yet, so the MySQL jail cannot see them. Set log_error_verbosity = 3 in MySQL's configuration";
        var password = infraSettings.MySqlAdminPassword;
        if (string.IsNullOrEmpty(password)) return $"{manual} (Trion does not know MySQL's root password).";
        try
        {
            var csb = new MySqlConnectionStringBuilder
            {
                Server            = "127.0.0.1",
                Port              = (uint)(DbPorts() is [var port, ..] ? port : 3306),
                UserID            = (infraSettings as WebInfraSettings)?.MySqlAdminUser ?? "root",
                Password          = password,
                ConnectionTimeout = 5,
            };
            await using var conn = new MySqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            await using var read = new MySqlCommand("SELECT VERSION()", conn);
            var version = (await read.ExecuteScalarAsync(ct))?.ToString() ?? "";
            if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) return null;

            await using var check = new MySqlCommand("SELECT @@GLOBAL.log_error_verbosity", conn);
            if (Convert.ToInt32(await check.ExecuteScalarAsync(ct)) >= 3) return null;
            // Kept across restarts (mysqld-auto.cnf), no restart needed
            await using var set = new MySqlCommand("SET PERSIST log_error_verbosity = 3", conn);
            await set.ExecuteNonQueryAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is MySqlException or InvalidOperationException or InvalidCastException or FormatException)
        {
            return $"{manual} (Trion could not: {ex.Message}).";
        }
    }

    /// <summary>MySQL's port as Trion set it up; empty (3306) when unknown.</summary>
    private int[] DbPorts()
    {
        try
        {
            return infra.SupportsManagement && infra.GetDatabaseOptions().Port is > 0 and <= 65535 and var port ? [port] : [];
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    public Task BanAsync(string address, CancellationToken ct = default) =>
        SendAsync(new Fail2banCommand("ban", Address: address.Trim()), ct);

    public Task UnbanAsync(string address, string? jail = null, CancellationToken ct = default) =>
        SendAsync(new Fail2banCommand("unban", Jail: jail, Address: address.Trim()), ct);

    /// <summary>nginx's HTTP and HTTPS ports as Trion set them up; empty (fail2ban's http,https) when unknown.</summary>
    private int[] WebPorts()
    {
        try
        {
            var web = infra.GetWebServerSettings();
            int[] ports = web.EnableHttps ? [web.HttpPort, web.HttpsPort] : [web.HttpPort];
            return [.. ports.Where(p => p is > 0 and <= 65535).Distinct()];
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<Fail2banResponse> SendAsync(Fail2banCommand cmd, CancellationToken ct)
    {
        if (!IsSupported) throw new InvalidOperationException("Trion manages fail2ban on Linux only.");
        var r = await agent.RunFail2banCommandAsync(cmd, ct)
                ?? throw new InvalidOperationException("Trion Agent is not running or not reachable.");
        if (!r.Success) throw new InvalidOperationException(string.IsNullOrWhiteSpace(r.Output) ? "fail2ban refused the change." : r.Output);
        return r;
    }

    private static Fail2banState ToState(Fail2banStatus? s)
    {
        if (s is null) return new Fail2banState(false, false, null, [], null, [], []);
        var jails = s.Jails.Select(j => new Fail2banJail(j.Name, j.Enabled, j.Running, j.CurrentlyFailed, j.TotalFailed,
            j.CurrentlyBanned, j.TotalBanned, j.Banned, j.BanTime, j.FindTime, j.MaxRetry)).ToList();
        var saved = s.Saved is { } c
            ? new Fail2banSettings(c.BanTimeMinutes, c.FindTimeMinutes, c.MaxRetry, c.TrustLocal, c.IgnoreIps)
            : null;
        return new Fail2banState(s.Installed, s.Running, s.Version, jails, saved, s.Saved?.Jails ?? [], s.Available, s.Other);
    }
}
