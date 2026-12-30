using Trion.Core.Database;
using Trion.Core.Infrastructure;
using Trion.Core.Infrastructure.Certificates;
using Trion.Core.WebServer;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Web.Services;

/// <summary>
/// Exposes MySQL, nginx and PHP to plugins through <see cref="IInfrastructureServices"/>.
/// Windows: the bundled portable copies (<see cref="IMySqlSetupService"/>,
/// <see cref="INginxPhpSetupService"/>), with versions from the official sites
/// (<see cref="PortableComponentInstaller"/>). Linux: the system packages through
/// Trion.Agent (<see cref="LinuxInfraBackend"/>). Elsewhere every service reports
/// <see cref="InfraServiceStatus.IsManaged"/> = false. Certificates: <see cref="CertificateManager"/>.
/// </summary>
public sealed class PluginInfrastructureAdapter : IInfrastructureServices, IDisposable
{
    private readonly IMySqlSetupService?         _mysql;
    private readonly INginxPhpSetupService?      _web;
    private readonly IInfraSettings?             _settings;
    private readonly PortableComponentInstaller? _portable;
    private readonly LinuxInfraBackend?          _linux;
    private readonly CertificateManager?         _certs;
    private readonly UpstreamVersionCatalog?     _catalog;

    public PluginInfrastructureAdapter(IServiceProvider services)
    {
        _mysql    = services.GetService<IMySqlSetupService>();
        _web      = services.GetService<INginxPhpSetupService>();
        _settings = services.GetService<IInfraSettings>();
        _portable = services.GetService<PortableComponentInstaller>();
        _linux    = services.GetService<LinuxInfraBackend>();
        _certs    = services.GetService<CertificateManager>();
        _catalog  = services.GetService<UpstreamVersionCatalog>();

        if (_mysql is not null)
        {
            _mysql.ProgressChanged         += OnMySqlMessage;
            _mysql.StatusChanged           += OnMySqlStatus;
            _mysql.DownloadProgressChanged += OnMySqlDownload;
        }
        if (_web is not null)
        {
            _web.ProgressChanged         += OnWebMessage;
            _web.StatusChanged           += OnWebStatus;
            _web.DownloadProgressChanged += OnWebDownload;
        }
        if (_portable is not null) _portable.Changed += OnComponentChanged;
        if (_linux    is not null) _linux.Changed    += OnComponentChanged;
        if (_certs    is not null) _certs.Changed    += OnCertChanged;
    }

    public event Action<InfraService>? ProgressChanged;

    public IReadOnlyList<InfraServiceStatus> GetStatuses() =>
        [.. Statuses().Select(s => s.Service == InfraService.Database
            ? s with { HoldsTrionSettings = HoldsTrionSettings.Value, Unmanaged = _linux is null ? _mysql?.FindUntracked() : null }
            : s)];

    // SDK 2.13: a mysqld running without Trion (Windows; on Linux systemd runs MySQL)
    public UnmanagedProcess? FindUnmanaged(InfraService service) =>
        service == InfraService.Database && _linux is null ? _mysql?.FindUntracked() : null;

    public Task AdoptAsync(InfraService service, int processId, CancellationToken ct = default) =>
        service == InfraService.Database ? MySql().AdoptAsync(processId, ct) : throw new NotSupportedException("Only MySQL can be taken over.");

    public Task ReplaceAsync(InfraService service, int processId, CancellationToken ct = default) =>
        service == InfraService.Database ? MySql().ReplaceAsync(processId, ct) : throw new NotSupportedException("Only MySQL can be replaced.");

    /// <summary>
    /// Trion's settings live in MySQL on this machine (trion-db.json), so the MySQL Trion manages
    /// here is the one they are in. Read once: moving the settings needs a restart anyway.
    /// </summary>
    private static readonly Lazy<bool> HoldsTrionSettings = new(() =>
    {
        try
        {
            var config = Trion.Core.Setup.SettingsStorage.Read();
            if (!config.IsMySql) return false;
            var host = new MySqlConnector.MySqlConnectionStringBuilder(config.ConnectionString).Server;
            return host is "127.0.0.1" or "localhost" or "::1" or "";
        }
        catch
        {
            return false;
        }
    });

    private const string HoldsSettingsMessage =
        "Trion keeps its own settings in this MySQL: stopping it would stop Trion too. " +
        "Stop Trion itself first.";

    private IReadOnlyList<InfraServiceStatus> Statuses()
    {
        if (_linux is not null)
        {
            var db  = _linux.InstalledVersion(InfraComponent.MySql) is not null;
            var web = _linux.InstalledVersion(InfraComponent.Nginx) is not null;
            // MariaDB or another server Trion did not install: used, never managed (no install over it, no Stop)
            var existing = db ? null : _linux.ExistingDatabaseServer();
            return
            [
                existing is not null
                    ? new InfraServiceStatus(InfraService.Database, $"{existing.Name} database", false, true, existing.IsRunning,
                        existing.Unit is { } unit ? LinuxInfraBackend.UnitPid(unit) : null, TimeSpan.Zero, false,
                        $"{existing.Label} was not installed by Trion: Trion uses it for its databases but leaves it to the system.")
                    : new InfraServiceStatus(InfraService.Database, "MySQL database", true, db, db && _linux.IsRunning(InfraComponent.MySql),
                        _linux.MainPid(InfraComponent.MySql), TimeSpan.Zero, _linux.IsBusy(InfraComponent.MySql), _linux.LastMessage(InfraComponent.MySql)),
                new InfraServiceStatus(InfraService.WebServer, "Web server (nginx + PHP)", true, web, web && _linux.IsRunning(InfraComponent.Nginx),
                    _linux.MainPid(InfraComponent.Nginx), TimeSpan.Zero,
                    _linux.IsBusy(InfraComponent.Nginx) || _linux.IsBusy(InfraComponent.Php),
                    CertMessage() ?? _linux.LastMessage(InfraComponent.Nginx)),
            ];
        }

        return
        [
            _mysql is null
                ? Unmanaged(InfraService.Database, "MySQL database")
                : new InfraServiceStatus(InfraService.Database, "MySQL database", true,
                    _mysql.IsInstalled || _mysql.IsUsingSystemMySQL, _mysql.IsProcessRunning, _mysql.ProcessId,
                    _mysql.Uptime, _mysql.IsRunning || (_portable?.IsBusy(InfraComponent.MySql) ?? false),
                    Busy(InfraComponent.MySql) ?? WithDownload(_mysql.LastMessage, _mysql.CurrentDownload)),
            _web is null
                ? Unmanaged(InfraService.WebServer, "Web server (nginx + PHP)")
                : new InfraServiceStatus(InfraService.WebServer, "Web server (nginx + PHP)", true,
                    _web.IsInstalled, _web.IsProcessRunning, _web.ProcessId,
                    _web.Uptime, _web.IsRunning || (_portable?.IsBusy(InfraComponent.Nginx) ?? false) || (_portable?.IsBusy(InfraComponent.Php) ?? false),
                    CertMessage() ?? Busy(InfraComponent.Nginx) ?? Busy(InfraComponent.Php) ?? WithDownload(_web.LastMessage, _web.CurrentDownload)),
        ];
    }

    public async Task InstallAsync(InfraService service, CancellationToken ct = default)
    {
        if (_linux is not null)
        {
            // The newest repository version of each part
            foreach (var c in Parts(service))
            {
                var v = (await _linux.GetAvailableAsync(c, ct)).FirstOrDefault()
                    ?? throw new InvalidOperationException($"No {c} package is available from {_linux.Source}.");
                await _linux.InstallAsync(c, v.Version, ct);
            }
            return;
        }
        await (service == InfraService.Database ? InstallDatabaseAsync(ct) : Web().RunStartupCheckAsync(ct));
    }

    public async Task StartAsync(InfraService service, CancellationToken ct = default)
    {
        if (_linux is not null)
        {
            foreach (var c in Parts(service).Reverse()) await _linux.StartAsync(c, ct);   // PHP-FPM before nginx
            return;
        }
        await (service == InfraService.Database ? MySql().StartAsync(ct: ct) : Web().StartAsync(ct: ct));
    }

    // Not through StopAsync: that refuses the database Trion keeps its settings in, a restart may
    public async Task RestartAsync(InfraService service, CancellationToken ct = default)
    {
        var s = Statuses().FirstOrDefault(x => x.Service == service);
        if (s is not { IsInstalled: true })
            throw new InvalidOperationException($"{s?.DisplayName ?? service.ToString()} is not installed.");
        if (_linux is not null)
        {
            // PHP-FPM before nginx, as on start
            foreach (var c in Parts(service).Reverse())
                await (s.IsProcessRunning ? _linux.RestartAsync(c, ct) : _linux.StartAsync(c, ct));
            return;
        }
        if (service == InfraService.Database)
        {
            if (s.IsProcessRunning) await MySql().StopAsync(ct);
            await MySql().StartAsync(ct: ct);
        }
        else
        {
            if (s.IsProcessRunning) await Web().StopAsync(ct);
            await Web().StartAsync(ct: ct);
        }
    }

    public async Task StopAsync(InfraService service, CancellationToken ct = default)
    {
        if (service == InfraService.Database && HoldsTrionSettings.Value)
            throw new InvalidOperationException(HoldsSettingsMessage);
        if (_linux is not null)
        {
            foreach (var c in Parts(service)) await _linux.StopAsync(c, ct);
            return;
        }
        await (service == InfraService.Database ? MySql().StopAsync(ct) : Web().StopAsync(ct));
    }

    public Task RepairAsync(InfraService service, CancellationToken ct = default) =>
        _linux is not null ? InstallAsync(service, ct)
        : service == InfraService.Database ? MySql().RepairAsync(ct) : Web().RepairAsync(ct);

    public async Task ReinstallAsync(InfraService service, CancellationToken ct = default)
    {
        if (_linux is not null) { await UninstallAsync(service, ct); await InstallAsync(service, ct); return; }
        await (service == InfraService.Database ? MySql().ReinstallAsync(ct) : Web().ReinstallAsync(ct));
    }

    public async Task UninstallAsync(InfraService service, CancellationToken ct = default)
    {
        if (_linux is not null)
        {
            foreach (var c in Parts(service)) await _linux.RemoveAsync(c, ct);
            return;
        }
        await (service == InfraService.Database ? MySql().UninstallAsync(ct) : Web().UninstallAsync(ct));
    }

    // -- Web server settings ------------------------------------------------------

    public WebServerSettings GetWebServerSettings()
    {
        var s = Settings();
        return new WebServerSettings(s.WebServerPort, s.EnableHttps, s.HttpsPort, s.SslCertPath, s.SslKeyPath);
    }

    public async Task SaveWebServerSettingsAsync(WebServerSettings value, CancellationToken ct = default)
    {
        var s = Settings();
        s.WebServerPort = value.HttpPort is > 0 and <= 65535 ? value.HttpPort : 80;
        s.EnableHttps   = value.EnableHttps;
        s.HttpsPort     = value.HttpsPort is > 0 and <= 65535 ? value.HttpsPort : 443;
        s.SslCertPath   = value.CertPath.Trim();
        s.SslKeyPath    = value.KeyPath.Trim();
        s.Save();
        await RewriteWebConfigAsync(ct);
    }

    public WebServerSettings GenerateSelfSignedCertificate()
    {
        if (_certs is not null)
        {
            _certs.CreateSelfSignedAsync(["localhost"], CancellationToken.None).GetAwaiter().GetResult();
            return GetWebServerSettings();
        }
        Web().GenerateSelfSignedCert();
        return GetWebServerSettings();
    }

    // -- SDK 2.4: versions -------------------------------------------------------------

    public bool SupportsManagement => _portable is not null || _linux is not null;

    /// <summary>
    /// The PHP version to check against security advisories (Services/PhpAdvisoryCheck.cs): the
    /// portable PHP on Windows; on Linux only a build that carries PHP's own release number.
    /// </summary>
    public string? ComparablePhpVersion() =>
        _linux is not null ? _linux.ComparablePhpVersion()
        : _portable?.InstalledVersion(InfraComponent.Php);

    public IReadOnlyList<InfraComponentInfo> GetComponents() =>
    [
        Component(InfraComponent.MySql, "MySQL"),
        Component(InfraComponent.Nginx, "nginx"),
        Component(InfraComponent.Php,   "PHP"),
    ];

    public async Task<IReadOnlyList<InfraVersion>> GetAvailableVersionsAsync(InfraComponent component, CancellationToken ct = default)
    {
        if (_linux is not null) return await _linux.GetAvailableAsync(component, ct);
        if (_portable is null) return [];
        var catalog = new List<InfraVersion>();
        foreach (var r in await Catalog().GetAsync(component, ct))
            catalog.Add(new InfraVersion(r.Version, r.Channel, r.Recommended));
        return catalog;
    }

    public Task InstallVersionAsync(InfraComponent component, string version, CancellationToken ct = default) =>
        _linux is not null ? _linux.InstallAsync(component, version, ct)
        : (_portable ?? throw Unsupported()).InstallAsync(component, version, ct);

    public Task RemoveComponentAsync(InfraComponent component, CancellationToken ct = default)
    {
        if (_linux is not null) return _linux.RemoveAsync(component, ct);
        // Windows: nginx and PHP are one web server; removing either removes both
        return component == InfraComponent.MySql ? MySql().UninstallAsync(ct) : Web().UninstallAsync(ct);
    }

    // -- SDK 2.4: configuration --------------------------------------------------------

    public DatabaseOptions GetDatabaseOptions()
    {
        var t = Settings().Tuning;
        return new DatabaseOptions(3306, t.DbAllowRemote, t.DbMaxConnections, t.DbBufferPoolMb, t.DbMaxPacketMb);
    }

    public async Task SaveDatabaseOptionsAsync(DatabaseOptions o, CancellationToken ct = default)
    {
        var s = Settings();
        var t = s.Tuning;
        t.DbAllowRemote    = o.AllowRemote;
        t.DbMaxConnections = Math.Max(0, o.MaxConnections);
        t.DbBufferPoolMb   = Math.Max(0, o.BufferPoolMb);
        t.DbMaxPacketMb    = Math.Clamp(o.MaxPacketMb, 1, 1024);
        s.Save();
        if (_linux is not null) await _linux.ApplyDatabaseConfigAsync(ct);
        else if (_mysql is { IsInstalled: true }) _mysql.GenerateMyIni();
    }

    public PhpOptions GetPhpOptions()
    {
        var t = Settings().Tuning;
        return new PhpOptions(t.PhpMemoryLimitMb, t.PhpUploadMaxMb, t.PhpMaxExecutionSeconds, t.PhpTimeZone, t.PhpExtensions);
    }

    public async Task SavePhpOptionsAsync(PhpOptions o, CancellationToken ct = default)
    {
        var s = Settings();
        var t = s.Tuning;
        t.PhpMemoryLimitMb       = Math.Clamp(o.MemoryLimitMb, 16, 16_384);
        t.PhpUploadMaxMb         = Math.Clamp(o.UploadMaxMb, 1, 4_096);
        t.PhpMaxExecutionSeconds = Math.Clamp(o.MaxExecutionSeconds, 0, 86_400);
        t.PhpTimeZone            = string.IsNullOrWhiteSpace(o.TimeZone) ? "UTC" : o.TimeZone.Trim();
        t.PhpExtensions          = [.. o.Extensions.Where(PhpExtensionCatalog.All.Contains).Distinct()];
        s.Save();
        if (_linux is not null) await _linux.ApplyPhpConfigAsync(ct);
        else _web?.RegeneratePhpIni();
    }

    public WebServerOptions GetWebServerOptions()
    {
        var t = Settings().Tuning;
        return new WebServerOptions(t.NginxServerName, t.NginxClientMaxBodyMb, t.NginxGzip);
    }

    public async Task SaveWebServerOptionsAsync(WebServerOptions o, CancellationToken ct = default)
    {
        var s = Settings();
        var t = s.Tuning;
        t.NginxServerName      = string.IsNullOrWhiteSpace(o.ServerName) ? "localhost" : o.ServerName.Trim();
        t.NginxClientMaxBodyMb = Math.Clamp(o.ClientMaxBodyMb, 1, 4_096);
        t.NginxGzip            = o.Gzip;
        s.Save();
        await RewriteWebConfigAsync(ct);
    }

    // -- The detailed options -------------------------------------------------------------

    public bool SupportsSiteOptions => SupportsManagement;

    public NginxSiteOptions GetNginxSiteOptions() => NginxSiteConfig.Clean(Settings().Tuning.NginxSite);

    public async Task SaveNginxSiteOptionsAsync(NginxSiteOptions o, CancellationToken ct = default)
    {
        // Refused with the reason, so a rule that would be left out is never saved silently
        foreach (var r in o.Rewrites ?? [])
            if (NginxSiteConfig.RewriteProblem(r) is { } why) throw new InvalidOperationException($"Rewrite \"{r.Pattern}\": {why}");
        foreach (var p in o.Proxies ?? [])
            if (NginxSiteConfig.ProxyProblem(p) is { } why) throw new InvalidOperationException($"Forwarded path \"{p.Path}\": {why}");
        if ((o.Proxies ?? []).GroupBy(p => p.Path.Trim()).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException($"The path {twice.Key} is forwarded twice.");
        foreach (var a in o.BlockedAddresses ?? [])
            if (!NginxSiteConfig.IsAddress(a?.Trim())) throw new InvalidOperationException($"\"{a}\" is not an address or a network (203.0.113.7, 198.51.100.0/24).");

        var s = Settings();
        s.Tuning.NginxSite = NginxSiteConfig.Clean(o);
        s.Save();
        await RewriteWebConfigAsync(ct);
    }

    public PhpIniOptions GetPhpIniOptions() => PhpIniConfig.Clean(Settings().Tuning.PhpIni);

    public async Task SavePhpIniOptionsAsync(PhpIniOptions o, CancellationToken ct = default)
    {
        foreach (var l in o.Other ?? [])
            if (PhpIniConfig.LineProblem(l) is { } why) throw new InvalidOperationException(why);

        var s = Settings();
        s.Tuning.PhpIni = PhpIniConfig.Clean(o);
        s.Save();
        if (_linux is not null) await _linux.ApplyPhpConfigAsync(ct);
        else _web?.RegeneratePhpIni();
    }

    // -- SDK 2.4: certificates ---------------------------------------------------------

    public CertificateInfo GetCertificate() => Certs().GetInfo();

    public Task<CertificateInfo> CreateSelfSignedCertificateAsync(IReadOnlyList<string> domains, CancellationToken ct = default) =>
        Certs().CreateSelfSignedAsync(domains, ct);

    public Task<CertificateInfo> UploadCertificateAsync(string certificatePem, string privateKeyPem, CancellationToken ct = default) =>
        Certs().UploadAsync(certificatePem, privateKeyPem, ct);

    public Task<CertificateInfo> RequestLetsEncryptCertificateAsync(IReadOnlyList<string> domains, string email, bool staging,
        CancellationToken ct = default)
    {
        // The challenge is answered by the web server, so it has to be up
        var web = GetStatuses().First(s => s.Service == InfraService.WebServer);
        if (!web.IsProcessRunning)
            throw new InvalidOperationException("Start the web server first: Let's Encrypt checks this machine through it.");
        return Certs().RequestLetsEncryptAsync(domains, email, staging, ct);
    }

    // -- Helpers ------------------------------------------------------------------

    private async Task RewriteWebConfigAsync(CancellationToken ct)
    {
        if (_linux is not null) { await _linux.ApplyWebConfigAsync(ct); return; }
        // Only regenerate a config that already exists -- install generates it otherwise.
        if (_web is { IsInstalled: true }) _web.GenerateNginxConf();
    }

    private InfraComponentInfo Component(InfraComponent c, string name)
    {
        if (_linux is not null)
            return new(c, name, _linux.Source, _linux.InstalledVersion(c), _linux.IsBusy(c), _linux.LastMessage(c));
        if (_portable is not null)
            return new(c, name, "portable", _portable.InstalledVersion(c), _portable.IsBusy(c), _portable.LastMessage(c));
        return new(c, name, "none", null, false, "Not managed by Trion on this system.");
    }

    private static InfraComponent[] Parts(InfraService s) =>
        s == InfraService.Database ? [InfraComponent.MySql] : [InfraComponent.Nginx, InfraComponent.Php];

    /// <summary>While a Let's Encrypt request runs, its current step.</summary>
    private string? CertMessage() => _certs is { IsBusy: true } c ? c.LastMessage : null;

    private string? Busy(InfraComponent c) =>
        _portable is not null && _portable.IsBusy(c) ? _portable.LastMessage(c) : null;

    /// <summary>MySQL's startup check installs when missing; start it afterwards like Trion.Desktop does.</summary>
    private async Task InstallDatabaseAsync(CancellationToken ct)
    {
        await MySql().RunStartupCheckAsync(ct);
        if (MySql().IsInstalled && !MySql().IsProcessRunning)
            await MySql().StartAsync(ct: ct);
    }

    private UpstreamVersionCatalog Catalog() => _catalog ?? throw Unsupported();

    private IMySqlSetupService MySql() =>
        _mysql ?? throw new PlatformNotSupportedException("The bundled MySQL is only managed by Trion on Windows.");

    private INginxPhpSetupService Web() =>
        _web ?? throw new PlatformNotSupportedException("The bundled web server is only managed by Trion on Windows.");

    private IInfraSettings Settings() =>
        _settings ?? throw new PlatformNotSupportedException("Trion does not manage the web server on this system.");

    private CertificateManager Certs() => _certs ?? throw Unsupported();

    private static NotSupportedException Unsupported() =>
        new("Trion does not manage MySQL, nginx and PHP on this system.");

    private static InfraServiceStatus Unmanaged(InfraService service, string name) =>
        new(service, name, false, false, false, null, TimeSpan.Zero, false,
            "Not managed by Trion on this system.");

    private static string WithDownload(string message, DownloadProgress? download) =>
        download is { Percent: > 0 } d ? $"{message} ({d.Percent}%)" : message;

    private void OnComponentChanged(InfraComponent c) =>
        ProgressChanged?.Invoke(c == InfraComponent.MySql ? InfraService.Database : InfraService.WebServer);
    private void OnCertChanged()                      => ProgressChanged?.Invoke(InfraService.WebServer);
    private void OnMySqlMessage(string _)             => ProgressChanged?.Invoke(InfraService.Database);
    private void OnMySqlStatus(bool _)                => ProgressChanged?.Invoke(InfraService.Database);
    private void OnMySqlDownload(DownloadProgress? _) => ProgressChanged?.Invoke(InfraService.Database);
    private void OnWebMessage(string _)               => ProgressChanged?.Invoke(InfraService.WebServer);
    private void OnWebStatus(bool _)                  => ProgressChanged?.Invoke(InfraService.WebServer);
    private void OnWebDownload(DownloadProgress? _)   => ProgressChanged?.Invoke(InfraService.WebServer);

    public void Dispose()
    {
        if (_mysql is not null)
        {
            _mysql.ProgressChanged         -= OnMySqlMessage;
            _mysql.StatusChanged           -= OnMySqlStatus;
            _mysql.DownloadProgressChanged -= OnMySqlDownload;
        }
        if (_web is not null)
        {
            _web.ProgressChanged         -= OnWebMessage;
            _web.StatusChanged           -= OnWebStatus;
            _web.DownloadProgressChanged -= OnWebDownload;
        }
        if (_portable is not null) _portable.Changed -= OnComponentChanged;
        if (_linux    is not null) _linux.Changed    -= OnComponentChanged;
        if (_certs    is not null) _certs.Changed    -= OnCertChanged;
    }
}
