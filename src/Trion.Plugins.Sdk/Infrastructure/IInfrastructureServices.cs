namespace Trion.Plugins.Sdk.Infrastructure;

public enum InfraService { Database, WebServer }

/// <summary>Snapshot of one bundled service.</summary>
/// <param name="IsManaged">
/// False when Trion does not manage this service on the host OS (on Linux, MySQL and
/// nginx/PHP come from the system package manager) -- every action is then unavailable.
/// </param>
/// <param name="IsBusy">True while an install/repair/uninstall operation is running.</param>
/// <param name="LastMessage">Latest progress or status message from the service.</param>
public sealed record InfraServiceStatus(
    InfraService Service,
    string       DisplayName,
    bool         IsManaged,
    bool         IsInstalled,
    bool         IsProcessRunning,
    int?         ProcessId,
    TimeSpan     Uptime,
    bool         IsBusy,
    string       LastMessage)
{
    /// <summary>
    /// Trion keeps its own settings in this database: stopping it would stop Trion with it, so the
    /// host refuses to and Stop all leaves it running. SDK 2.6.
    /// </summary>
    public bool HoldsTrionSettings { get; init; }

    /// <summary>
    /// While Trion's copy is not running: a copy of the program that runs without Trion keeping track of it
    /// (<see cref="IInfrastructureServices.FindUnmanaged"/>), else null. SDK 2.13.
    /// </summary>
    public UnmanagedProcess? Unmanaged { get; init; }
}

/// <summary>nginx settings. Empty certificate paths mean Trion's self-signed default.</summary>
public sealed record WebServerSettings(int HttpPort, bool EnableHttps, int HttpsPort, string CertPath, string KeyPath);

/// <summary>
/// The bundled portable MySQL and nginx + PHP web server -- the Trion.Web counterpart
/// of Trion.Desktop's database / web-server toggles and its Settings maintenance tab.
/// Long-running actions report through <see cref="ProgressChanged"/> and
/// <see cref="InfraServiceStatus.LastMessage"/>; they throw on failure.
/// </summary>
public interface IInfrastructureServices
{
    IReadOnlyList<InfraServiceStatus> GetStatuses();

    /// <summary>Fired (from a background thread) on any state change or progress message.</summary>
    event Action<InfraService>? ProgressChanged;

    /// <summary>Downloads, extracts and configures the service if it is missing, then starts it.</summary>
    Task InstallAsync(InfraService service, CancellationToken ct = default);

    Task StartAsync(InfraService service, CancellationToken ct = default);
    Task StopAsync(InfraService service, CancellationToken ct = default);

    /// <summary>
    /// Restarts the service (starts it when it is stopped): applies saved settings. Also the
    /// database Trion keeps its own settings in, which <see cref="StopAsync"/> refuses; Trion and
    /// the game servers lose it for a few seconds. Throws when it is not installed. SDK 2.6.
    /// </summary>
    async Task RestartAsync(InfraService service, CancellationToken ct = default)
    {
        var s = GetStatuses().FirstOrDefault(x => x.Service == service);
        if (s is not { IsInstalled: true })
            throw new InvalidOperationException($"{s?.DisplayName ?? service.ToString()} is not installed.");
        if (s.IsProcessRunning) await StopAsync(service, ct);
        await StartAsync(service, ct);
    }

    // -- SDK 2.13: a copy that runs without Trion ------------------------------------

    /// <summary>
    /// A copy of the service's program that runs while Trion's is not tracked as running (left by the Trion before
    /// an update, started by hand, another installation), else null. Ask before Start: <c>InfraStart.StartAsync</c>
    /// does. Windows only today (on Linux the system's service manager runs them).
    /// </summary>
    UnmanagedProcess? FindUnmanaged(InfraService service) => null;

    /// <summary>Takes that process over as the running service (Stop and Restart then act on it).</summary>
    Task AdoptAsync(InfraService service, int processId, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Stops that process (gracefully first, then by force) and starts Trion's copy.</summary>
    Task ReplaceAsync(InfraService service, int processId, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Re-checks the installation and repairs missing or broken files.</summary>
    Task RepairAsync(InfraService service, CancellationToken ct = default);

    /// <summary>Uninstalls and installs again. For the database, all data is lost.</summary>
    Task ReinstallAsync(InfraService service, CancellationToken ct = default);

    /// <summary>Stops the service and deletes its files. For the database, all data is lost.</summary>
    Task UninstallAsync(InfraService service, CancellationToken ct = default);

    // -- Web server settings ------------------------------------------------------

    WebServerSettings GetWebServerSettings();

    /// <summary>Saves the settings and regenerates nginx.conf; restart the web server to apply.</summary>
    Task SaveWebServerSettingsAsync(WebServerSettings settings, CancellationToken ct = default);

    /// <summary>Creates a self-signed TLS certificate and points the settings at it.</summary>
    WebServerSettings GenerateSelfSignedCertificate();

    // -- SDK 2.4: versions, configuration, certificates ---------------------------
    // Default implementations throw, so a module can check SupportsManagement first.

    /// <summary>True when the host implements the members below (Trion Control Panel with SDK 2.4+).</summary>
    bool SupportsManagement => false;

    /// <summary>MySQL, nginx and PHP: how they are installed here and which version is.</summary>
    IReadOnlyList<InfraComponentInfo> GetComponents() => throw new NotSupportedException();

    /// <summary>Versions that can be installed, newest first (Windows: the official sites; Linux: the package repositories).</summary>
    Task<IReadOnlyList<InfraVersion>> GetAvailableVersionsAsync(InfraComponent component, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// Installs that version, or switches an installed one to it, keeping data and settings.
    /// MySQL cannot be downgraded over existing data; that throws (reinstall instead).
    /// </summary>
    Task InstallVersionAsync(InfraComponent component, string version, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>Removes the component (MySQL: its data too).</summary>
    Task RemoveComponentAsync(InfraComponent component, CancellationToken ct = default) =>
        throw new NotSupportedException();

    DatabaseOptions GetDatabaseOptions() => throw new NotSupportedException();

    /// <summary>Saves and rewrites the MySQL configuration; restart MySQL to apply.</summary>
    Task SaveDatabaseOptionsAsync(DatabaseOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    PhpOptions GetPhpOptions() => throw new NotSupportedException();

    /// <summary>Saves and rewrites php.ini; restart the web server to apply.</summary>
    Task SavePhpOptionsAsync(PhpOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    WebServerOptions GetWebServerOptions() => throw new NotSupportedException();

    /// <summary>Saves and rewrites the nginx configuration; restart the web server to apply.</summary>
    Task SaveWebServerOptionsAsync(WebServerOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    // -- The detailed options (SiteOptions.cs). Check SupportsSiteOptions first: an older host has none.

    /// <summary>True when the host implements the four members below.</summary>
    bool SupportsSiteOptions => false;

    NginxSiteOptions GetNginxSiteOptions() => throw new NotSupportedException();

    /// <summary>
    /// Saves them and rewrites the nginx configuration (Linux: nginx takes it at once; Windows: restart the web
    /// server). Throws with the reason when a rewrite rule or a forwarded path is not well-formed.
    /// </summary>
    Task SaveNginxSiteOptionsAsync(NginxSiteOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    PhpIniOptions GetPhpIniOptions() => throw new NotSupportedException();

    /// <summary>Saves them and rewrites php.ini; restart the web server to apply. Throws with the reason when a setting is not taken.</summary>
    Task SavePhpIniOptionsAsync(PhpIniOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    CertificateInfo GetCertificate() => throw new NotSupportedException();

    /// <summary>A new self-signed certificate for these host names / IP addresses.</summary>
    Task<CertificateInfo> CreateSelfSignedCertificateAsync(IReadOnlyList<string> domains, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>Uses an existing certificate: PEM certificate (chain) and PEM private key.</summary>
    Task<CertificateInfo> UploadCertificateAsync(string certificatePem, string privateKeyPem, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// Gets a certificate from Let's Encrypt (HTTP-01: the domains must point at this machine
    /// and port 80 must reach the web server). It is renewed automatically.
    /// </summary>
    Task<CertificateInfo> RequestLetsEncryptCertificateAsync(IReadOnlyList<string> domains, string email, bool staging,
        CancellationToken ct = default) => throw new NotSupportedException();
}
