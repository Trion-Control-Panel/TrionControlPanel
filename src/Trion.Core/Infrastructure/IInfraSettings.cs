namespace Trion.Core.Infrastructure;

/// <summary>
/// The settings <see cref="Database.MySqlSetupService"/> and
/// <see cref="WebServer.NginxPhpSetupService"/> read and write. Trion.Desktop backs this
/// with its AppSettings file; Trion.Web with its settings database.
/// </summary>
public interface IInfraSettings
{
    // -- Shared ------------------------------------------------------------------
    bool   ConsoleHide          { get; set; }
    bool   ServerCrashDetection { get; set; }

    // -- MySQL -------------------------------------------------------------------
    bool   DBInstalled        { get; set; }
    string DBLocation         { get; set; }
    string DBWorkingDir       { get; set; }
    string DBExeLoc           { get; set; }
    string DBExeName          { get; set; }
    string MySqlAdminPassword { get; set; }

    // -- Web server (nginx + PHP) -------------------------------------------------
    bool   WebServerInstalled { get; set; }
    string WebServerLocation  { get; set; }
    int    WebServerPort      { get; set; }
    bool   EnableHttps        { get; set; }
    int    HttpsPort          { get; set; }
    string SslCertPath        { get; set; }
    string SslKeyPath         { get; set; }

    /// <summary>Persists the current values.</summary>
    /// <summary>
    /// Settings → Infrastructure choices (ports aside). Hosts that do not store them (the
    /// retired Desktop app) get the defaults.
    /// </summary>
    InfraTuning Tuning { get => new(); set { } }

    void Save();
}

/// <summary>Host callbacks the infrastructure setup services need.</summary>
public interface IInfraHost
{
    /// <summary>Phoenix API base URL the MySQL / web server packages are downloaded from.</summary>
    string ApiBaseUrl { get; }

    /// <summary>The active Phoenix API key (sent as X-API-Key on package downloads), or null.</summary>
    Task<string?> GetActiveApiKeyAsync(CancellationToken ct = default);

    /// <summary>Surfaces a user-facing status message (Desktop: notification bell; Web: event log).</summary>
    void Notify(string message);
}
