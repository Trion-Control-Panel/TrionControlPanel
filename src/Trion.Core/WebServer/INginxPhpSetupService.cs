using Trion.Core.Database;

namespace Trion.Core.WebServer;

/// <summary>Live snapshot of a web server package download in progress.</summary>
public interface INginxPhpSetupService
{
    // -- Installation state ----------------------------------------------------

    /// <summary>True when both nginx and php-cgi binaries are present on this machine.</summary>
    bool IsInstalled { get; }

    // -- Setup operation state -------------------------------------------------

    /// <summary>True while RunStartupCheckAsync is executing (download / extract / init).</summary>
    bool IsRunning { get; }

    /// <summary>The most recent progress message (empty string before first run).</summary>
    string LastMessage { get; }

    /// <summary>
    /// The most recent download snapshot while a download is active; null otherwise.
    /// Always null on Linux (package manager handles downloads transparently).
    /// </summary>
    DownloadProgress? CurrentDownload { get; }

    // -- Process state ---------------------------------------------------------

    /// <summary>True when the nginx process / systemd service is alive.</summary>
    bool IsProcessRunning { get; }

    /// <summary>The OS process ID of the running nginx, or null if not running.</summary>
    int? ProcessId { get; }

    /// <summary>Wall-clock time when the service was last started, or null.</summary>
    DateTime? StartTime { get; }

    /// <summary>How long the web server has been running. Zero when not running.</summary>
    TimeSpan Uptime { get; }

    // -- Events ----------------------------------------------------------------

    /// <summary>Raised on every progress step and once more when the setup operation finishes.</summary>
    event Action<string>? ProgressChanged;

    /// <summary>
    /// Raised during active downloads with live speed / ETA / size data.
    /// Raised with <c>null</c> when the download completes or is aborted.
    /// Never raised on Linux (package manager handles downloads transparently).
    /// </summary>
    event Action<DownloadProgress?>? DownloadProgressChanged;

    /// <summary>Raised when nginx starts (<c>true</c>) or stops / crashes (<c>false</c>).</summary>
    event Action<bool>? StatusChanged;

    // -- Setup -----------------------------------------------------------------

    /// <summary>
    /// Called once at startup (if WebServerAutoStart is enabled).
    /// Installs nginx + PHP if absent, starts them if not running.
    /// </summary>
    Task RunStartupCheckAsync(CancellationToken ct = default);

    /// <summary>
    /// Writes (or refreshes) nginx configuration tuned to the current hardware.
    /// No-op on Linux (system nginx uses /etc/nginx/).
    /// </summary>
    void GenerateNginxConf();

    /// <summary>
    /// Generates a self-signed RSA-2048 / SHA-256 certificate + PKCS8 key (PEM) valid
    /// for 10 years and writes them to <c>webserver/ssl/</c>.
    /// Updates <c>AppSettings.SslCertPath</c> and <c>SslKeyPath</c> then saves settings.
    /// No-op if both files already exist.  Always a no-op on Linux.
    /// </summary>
    void GenerateSelfSignedCert();

    /// <summary>Rewrites php.ini from the current settings (no-op until PHP is installed).</summary>
    void RegeneratePhpIni() { }

    // -- Lifecycle -------------------------------------------------------------

    /// <summary>Starts nginx and php-cgi. No-op if already running.</summary>
    Task StartAsync(bool? hideConsole = null, CancellationToken ct = default);

    /// <summary>Gracefully stops nginx and kills php-cgi. No-op if not running.</summary>
    Task StopAsync(CancellationToken ct = default);

    /// <summary>
    /// Called once when Trion starts: a web server that kept running while Trion was restarted is taken back,
    /// so it is known again. Nothing to do on Linux, where the system keeps the services.
    /// </summary>
    Task RecoverAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Regenerates config and restarts both processes.</summary>
    Task RepairAsync(CancellationToken ct = default);

    /// <summary>
    /// Stops nginx + php-cgi and removes the installation.
    /// On Linux, removes the packages.
    /// On Windows, deletes the entire portable webserver/ folder.
    /// </summary>
    Task UninstallAsync(CancellationToken ct = default);

    /// <summary>Runs UninstallAsync then a full RunStartupCheckAsync.</summary>
    Task ReinstallAsync(CancellationToken ct = default);
}
