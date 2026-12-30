namespace Trion.Plugins.Sdk.Infrastructure;

// SDK 2.4: versions, configuration and certificates of the bundled MySQL / nginx / PHP.
// The matching IInfrastructureServices members have default implementations that throw
// NotSupportedException, so a host older than 2.4 is detected with SupportsManagement.

/// <summary>One installable piece of the infrastructure.</summary>
public enum InfraComponent { MySql, Nginx, Php }

/// <summary>
/// How Trion installs it on this machine: "portable" (Windows: downloads into Trion's
/// folder), "apt" / "dnf" (Linux: the system package manager, through Trion.Agent), or
/// "none" when Trion cannot manage it here.
/// </summary>
public sealed record InfraComponentInfo(
    InfraComponent Component,
    string         DisplayName,
    string         Source,
    string?        InstalledVersion,
    bool           IsBusy,
    string         LastMessage);

/// <summary>A version that can be installed. <see cref="Channel"/> e.g. "LTS", "stable", "mainline", "end of life".</summary>
public sealed record InfraVersion(
    string Version,
    string Channel,
    bool   Recommended);

/// <summary>MySQL settings Trion writes into its configuration. 0 means "tune automatically".</summary>
public sealed record DatabaseOptions(
    int  Port,
    bool AllowRemote,
    int  MaxConnections,
    int  BufferPoolMb,
    int  MaxPacketMb);

/// <summary>PHP settings Trion writes into php.ini.</summary>
public sealed record PhpOptions(
    int                   MemoryLimitMb,
    int                   UploadMaxMb,
    int                   MaxExecutionSeconds,
    string                TimeZone,
    IReadOnlyList<string> Extensions);

/// <summary>nginx settings besides the ports in <see cref="WebServerSettings"/>.</summary>
public sealed record WebServerOptions(
    string ServerName,
    int    ClientMaxBodyMb,
    bool   Gzip);

/// <summary>
/// The TLS certificate the web server uses. <see cref="Source"/>: "none", "self-signed",
/// "uploaded" or "letsencrypt".
/// </summary>
public sealed record CertificateInfo(
    string                Source,
    string?               Subject,
    IReadOnlyList<string> Domains,
    string?               Issuer,
    DateTimeOffset?       NotAfter,
    string?               LetsEncryptEmail,
    bool                  AutoRenew,
    string?               LastError);

/// <summary>PHP extensions Trion offers to switch on (those bundled with PHP on Windows and packaged on Linux).</summary>
public static class PhpExtensionCatalog
{
    public static readonly IReadOnlyList<string> All =
        ["mysqli", "pdo_mysql", "mbstring", "openssl", "curl", "gd", "intl", "zip", "fileinfo", "exif", "sodium", "bcmath", "soap", "xsl"];

    public static readonly IReadOnlyList<string> Defaults = ["mysqli", "pdo_mysql", "mbstring", "openssl", "curl"];
}
