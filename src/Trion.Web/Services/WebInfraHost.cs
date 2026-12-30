using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Infrastructure;
using Trion.Core.Logging;

namespace Trion.Web.Services;

/// <summary>
/// <see cref="IInfraSettings"/> for Trion.Web, persisted as one JSON blob in the settings
/// database. The MySQL admin login is stored under <c>mysql:admin_user</c> (root, or trion_admin on a
/// server Trion did not install) and <c>mysql:admin_password</c> -- the same keys
/// RepackDatabaseProvisioner reads -- so repack databases are created with it.
/// </summary>
public sealed class WebInfraSettings : IInfraSettings
{
    private const string Key           = "infra:settings";
    private const string AdminUserKey  = "mysql:admin_user";
    private const string AdminPassKey  = "mysql:admin_password";

    private readonly ISettingsRepository _repo;
    private readonly Values              _v;
    private string                       _adminPassword;
    private string                       _adminUser;

    public WebInfraSettings(ISettingsRepository repo)
    {
        _repo = repo;
        // Constructed once (singleton) on first use -- a blocking read of the local settings DB is fine here.
        _v             = repo.GetAsync<Values>(Key).GetAwaiter().GetResult() ?? new Values();
        _adminPassword = repo.GetAsync<string>(AdminPassKey).GetAwaiter().GetResult() ?? "";
        _adminUser     = repo.GetAsync<string>(AdminUserKey).GetAwaiter().GetResult() is { Length: > 0 } u ? u : "root";
        // No admin login stored: the one the owner gave in setup for their own MySQL ("A server I already have")
        if (_adminPassword.Length == 0 && Trion.Core.Setup.LocalMySql.SetupLogin is { } given)
            (_adminUser, _adminPassword) = given;
    }

    public bool   ConsoleHide          { get => _v.ConsoleHide;          set => _v.ConsoleHide          = value; }
    public bool   ServerCrashDetection { get => _v.ServerCrashDetection; set => _v.ServerCrashDetection = value; }
    public bool   DBInstalled          { get => _v.DBInstalled;          set => _v.DBInstalled          = value; }
    public string DBLocation           { get => _v.DBLocation;           set => _v.DBLocation           = value; }
    public string DBWorkingDir         { get => _v.DBWorkingDir;         set => _v.DBWorkingDir         = value; }
    public string DBExeLoc             { get => _v.DBExeLoc;             set => _v.DBExeLoc             = value; }
    public string DBExeName            { get => _v.DBExeName;            set => _v.DBExeName            = value; }
    public string MySqlAdminPassword   { get => _adminPassword;          set => _adminPassword          = value; }
    /// <summary>The login <see cref="MySqlAdminPassword"/> belongs to: root, or trion_admin (a server Trion did not install).</summary>
    public string MySqlAdminUser       { get => _adminUser;              set => _adminUser              = value; }
    public bool   WebServerInstalled   { get => _v.WebServerInstalled;   set => _v.WebServerInstalled   = value; }
    public string WebServerLocation    { get => _v.WebServerLocation;    set => _v.WebServerLocation    = value; }
    public int    WebServerPort        { get => _v.WebServerPort;        set => _v.WebServerPort        = value; }
    public bool   EnableHttps          { get => _v.EnableHttps;          set => _v.EnableHttps          = value; }
    public int    HttpsPort            { get => _v.HttpsPort;            set => _v.HttpsPort            = value; }
    public string SslCertPath          { get => _v.SslCertPath;          set => _v.SslCertPath          = value; }
    public string SslKeyPath           { get => _v.SslKeyPath;           set => _v.SslKeyPath           = value; }
    public InfraTuning Tuning          { get => _v.Tuning;               set => _v.Tuning               = value; }

    public void Save() => Task.Run(async () =>
    {
        await _repo.SetAsync(Key, _v);
        if (!string.IsNullOrEmpty(_adminPassword))
        {
            await _repo.SetAsync(AdminUserKey, _adminUser);
            await _repo.SetAsync(AdminPassKey, _adminPassword);
        }
    }).GetAwaiter().GetResult();

    /// <summary>Defaults match Trion.Desktop's AppSettings.</summary>
    private sealed class Values
    {
        public bool   ConsoleHide          { get; set; } = true;
        public bool   ServerCrashDetection { get; set; }
        public bool   DBInstalled          { get; set; }
        public string DBLocation           { get; set; } = "";
        public string DBWorkingDir         { get; set; } = "";
        public string DBExeLoc             { get; set; } = "";
        public string DBExeName            { get; set; } = "mysqld";
        public bool   WebServerInstalled   { get; set; }
        public string WebServerLocation    { get; set; } = "";
        public int    WebServerPort        { get; set; } = 80;
        public bool   EnableHttps          { get; set; }
        public int    HttpsPort            { get; set; } = 443;
        public string SslCertPath          { get; set; } = "";
        public string SslKeyPath           { get; set; } = "";
        public InfraTuning Tuning          { get; set; } = new();
    }
}

/// <summary>Trion.Web host callbacks: Phoenix identity for the API key, the Trion log for notices.</summary>
public sealed class WebInfraHost : IInfraHost
{
    private readonly PhoenixIdentityService _identity;
    private readonly ILogger                _log;

    public WebInfraHost(PhoenixIdentityService identity, TrionLogger trionLogger)
    {
        _identity = identity;
        _log      = trionLogger.CreateLogger("Infrastructure");
    }

    public string ApiBaseUrl => PhoenixBackend.Host;

    public Task<string?> GetActiveApiKeyAsync(CancellationToken ct = default) => _identity.GetActiveKeyAsync(ct);

    // Shows up in the Event Log plugin via TrionLogger's recent-entries buffer.
    public void Notify(string message) => _log.LogInformation("{Message}", message);
}
