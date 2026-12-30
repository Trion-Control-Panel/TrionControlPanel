using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Core.Infrastructure.Certificates;

/// <summary>Where the web server's certificate lives and how the web server picks up a new one.</summary>
public interface ICertificateStore
{
    /// <summary>The current certificate chain (PEM), or null when there is none.</summary>
    string? ReadCertificatePem();

    /// <summary>Stores the certificate chain and its key (PEM) where nginx reads them.</summary>
    Task WriteAsync(string certificatePem, string privateKeyPem, CancellationToken ct);

    /// <summary>Makes http://&lt;domain&gt;/.well-known/acme-challenge/&lt;token&gt; return <paramref name="content"/>.</summary>
    Task WriteChallengeAsync(string token, string content, CancellationToken ct);

    Task RemoveChallengeAsync(string token, CancellationToken ct);

    /// <summary>Turns HTTPS on with the stored certificate and reloads the web server if it runs.</summary>
    Task ApplyAsync(CancellationToken ct);

    /// <summary>The HTTP port the web server listens on (Let's Encrypt only checks port 80).</summary>
    int HttpPort { get; }

    /// <summary>A file only Trion Control Panel reads and writes, for the Let's Encrypt account key.</summary>
    string AccountKeyPath { get; }
}

/// <summary>
/// The web server's TLS certificate (Settings → Infrastructure → Certificates): a
/// self-signed one, one the user uploads, or one from Let's Encrypt, which
/// <see cref="RenewIfDueAsync"/> renews 30 days before it expires.
/// </summary>
public sealed partial class CertificateManager
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private readonly IInfraSettings    _settings;
    private readonly ICertificateStore _store;
    private readonly ILogger?          _log;
    private readonly SemaphoreSlim     _gate = new(1, 1);

    public CertificateManager(IInfraSettings settings, ICertificateStore store, ILogger? log = null)
    {
        _settings = settings;
        _store    = store;
        _log      = log;
    }

    /// <summary>Progress of a running Let's Encrypt request, for the page.</summary>
    public string LastMessage { get; private set; } = "";
    public bool   IsBusy      { get; private set; }
    public event Action? Changed;

    public CertificateInfo GetInfo()
    {
        var t = _settings.Tuning;
        X509Certificate2? cert = null;
        try
        {
            var pem = _store.ReadCertificatePem();
            if (pem is not null) cert = X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException) { }

        if (cert is null)
            return new CertificateInfo("none", null, [], null, null, null, false, Empty(t.CertLastError));

        using (cert)
        {
            var source = t.CertSource is "self-signed" or "uploaded" or "letsencrypt" ? t.CertSource
                : cert.Subject == cert.Issuer ? "self-signed" : "uploaded";
            return new CertificateInfo(source, cert.GetNameInfo(X509NameType.SimpleName, false), Names(cert),
                cert.GetNameInfo(X509NameType.SimpleName, true), cert.NotAfter.ToUniversalTime(),
                source == "letsencrypt" ? t.LetsEncryptEmail : null, source == "letsencrypt", Empty(t.CertLastError));
        }
    }

    public async Task<CertificateInfo> CreateSelfSignedAsync(IReadOnlyList<string> domains, CancellationToken ct)
    {
        var names = Clean(domains, allowIp: true, allowLocal: true);
        if (names.Count == 0) names = ["localhost"];

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={names[0]}, O=Trion Control Panel", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        // localhost also covers the loopback addresses; each name and address once
        List<string> all = names.Contains("localhost") ? [.. names, "127.0.0.1", "::1"] : names;
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in all.Select(n => IPAddress.TryParse(n, out var ip) ? ip.ToString() : n).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(n);
        }
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

        await SaveAsync(cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem(), "self-signed", names, ct);
        return GetInfo();
    }

    public async Task<CertificateInfo> UploadAsync(string certificatePem, string privateKeyPem, CancellationToken ct)
    {
        if (certificatePem.Length > 64_000 || privateKeyPem.Length > 16_000)
            throw new ArgumentException("That file is too big for a certificate.");
        X509Certificate2 pair;
        try
        {
            // Fails when the key does not belong to the certificate
            pair = X509Certificate2.CreateFromPem(certificatePem, privateKeyPem);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException($"The certificate and key do not fit together or are not PEM: {ex.Message}");
        }
        using (pair)
        {
            if (pair.NotAfter.ToUniversalTime() < DateTime.UtcNow)
                throw new ArgumentException($"This certificate expired on {pair.NotAfter:d}.");
            await SaveAsync(certificatePem.Trim() + "\n", privateKeyPem.Trim() + "\n", "uploaded", Names(pair), ct);
        }
        return GetInfo();
    }

    public async Task<CertificateInfo> RequestLetsEncryptAsync(IReadOnlyList<string> domains, string email, bool staging, CancellationToken ct)
    {
        var names = Clean(domains, allowIp: false, allowLocal: false);
        if (names.Count == 0)
            throw new ArgumentException("Enter the domain name(s) that point to this server, e.g. play.example.com.");
        if (names.Any(n => n.StartsWith("*.", StringComparison.Ordinal)))
            throw new ArgumentException("Wildcard names need a DNS challenge; enter each host name instead.");
        if (!EmailRegex().IsMatch(email ?? ""))
            throw new ArgumentException("Enter a valid e-mail address; Let's Encrypt writes to it before a certificate expires.");
        if (_store.HttpPort != 80)
            throw new InvalidOperationException($"Let's Encrypt checks port 80, but the web server listens on {_store.HttpPort}. Set the HTTP port to 80 first.");

        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("A certificate request is already running.");
        IsBusy = true;
        var progress = new Progress<string>(m => { LastMessage = m; Changed?.Invoke(); });
        try
        {
            using var accountKey = LoadOrCreateAccountKey();
            using var acme       = new AcmeClient(accountKey, staging);
            using var certKey    = RSA.Create(2048);

            var chain = await acme.IssueAsync(names, email!, certKey,
                (token, content) => _store.WriteChallengeAsync(token, content, ct),
                token => _store.RemoveChallengeAsync(token, ct),
                progress, ct);

            var t = _settings.Tuning;
            t.LetsEncryptEmail   = email!;
            t.LetsEncryptStaging = staging;
            await SaveAsync(chain, certKey.ExportPkcs8PrivateKeyPem(), "letsencrypt", names, ct);
            LastMessage = staging ? "Test certificate installed (Let's Encrypt staging)." : "Certificate installed.";
            return GetInfo();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _settings.Tuning.CertLastError = ex.Message;
            _settings.Save();
            LastMessage = ex.Message;
            throw;
        }
        finally
        {
            IsBusy = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Renews a Let's Encrypt certificate that expires within 30 days. Call daily.</summary>
    public async Task RenewIfDueAsync(CancellationToken ct)
    {
        var t    = _settings.Tuning;
        var info = GetInfo();
        if (t.CertSource != "letsencrypt" || info.NotAfter is not { } end || end - DateTimeOffset.UtcNow > RenewBefore) return;

        _log?.LogInformation("Renewing the Let's Encrypt certificate (expires {End:d}).", end);
        try
        {
            await RequestLetsEncryptAsync(t.CertDomains, t.LetsEncryptEmail, t.LetsEncryptStaging, ct);
            _log?.LogInformation("Let's Encrypt certificate renewed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning("Let's Encrypt renewal failed: {Error}", ex.Message);
        }
    }

    // -- Helpers ---------------------------------------------------------------------------

    private async Task SaveAsync(string certPem, string keyPem, string source, IReadOnlyList<string> names, CancellationToken ct)
    {
        await _store.WriteAsync(certPem, keyPem, ct);
        var t = _settings.Tuning;
        t.CertSource    = source;
        t.CertDomains   = [.. names];
        t.CertLastError = "";
        _settings.Save();
        await _store.ApplyAsync(ct);
    }

    private ECDsa LoadOrCreateAccountKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = _store.AccountKeyPath;
        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            return key;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return key;
    }

    private static List<string> Names(X509Certificate2 cert)
    {
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        var list = san is null ? [] : san.EnumerateDnsNames().Concat(san.EnumerateIPAddresses().Select(ip => ip.ToString())).Distinct().ToList();
        return list.Count > 0 ? list : [cert.GetNameInfo(X509NameType.SimpleName, false)];
    }

    /// <summary>Host names (and IPs when allowed), trimmed, lower-case, without duplicates.</summary>
    private static List<string> Clean(IReadOnlyList<string> raw, bool allowIp, bool allowLocal) =>
        raw.SelectMany(r => (r ?? "").Split([',', ' ', ';', '\n'], StringSplitOptions.RemoveEmptyEntries))
           .Select(n => n.Trim().TrimEnd('.').ToLowerInvariant())
           .Where(n => (allowIp && IPAddress.TryParse(n, out _)) || HostRegex().IsMatch(n))
           .Where(n => allowLocal || (n != "localhost" && n.Contains('.') && !IPAddress.TryParse(n, out _)))
           .Distinct()
           .Take(50)
           .ToList();

    private static string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?\.)*[a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^[^@\s]{1,64}@[^@\s]{1,255}\.[A-Za-z]{2,}$")]
    private static partial Regex EmailRegex();
}

/// <summary>Windows: the portable nginx's ssl/ and acme/ folders under Trion's own folder.</summary>
public sealed class PortableCertificateStore(IInfraSettings settings, WebServer.INginxPhpSetupService web) : ICertificateStore
{
    private static readonly string SslDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "webserver", "ssl");
    private static readonly string CertFile = Path.Combine(SslDir, "trion_cert.pem");
    private static readonly string KeyFile  = Path.Combine(SslDir, "trion_key.pem");

    public int    HttpPort       => settings.WebServerPort > 0 ? settings.WebServerPort : 80;
    public string AccountKeyPath => Path.Combine(SslDir, "letsencrypt-account.pem");

    public string? ReadCertificatePem()
    {
        var path = !string.IsNullOrEmpty(settings.SslCertPath) ? settings.SslCertPath : CertFile;
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public async Task WriteAsync(string certificatePem, string privateKeyPem, CancellationToken ct)
    {
        Directory.CreateDirectory(SslDir);
        await File.WriteAllTextAsync(CertFile, certificatePem, ct);
        await File.WriteAllTextAsync(KeyFile, privateKeyPem, ct);
        settings.SslCertPath = CertFile;
        settings.SslKeyPath  = KeyFile;
        settings.Save();
    }

    public async Task WriteChallengeAsync(string token, string content, CancellationToken ct)
    {
        var dir = Path.Combine(WebServer.NginxPhpSetupService.AcmeDir, ".well-known", "acme-challenge");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, token), content, ct);
    }

    public Task RemoveChallengeAsync(string token, CancellationToken ct)
    {
        var file = Path.Combine(WebServer.NginxPhpSetupService.AcmeDir, ".well-known", "acme-challenge", token);
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }

    public async Task ApplyAsync(CancellationToken ct)
    {
        settings.EnableHttps = true;
        settings.Save();
        if (!web.IsInstalled) return;
        web.GenerateNginxConf();
        if (web.IsProcessRunning)
        {
            await web.StopAsync(ct);
            await web.StartAsync(ct: ct);
        }
    }
}
