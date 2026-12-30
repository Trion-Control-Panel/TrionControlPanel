using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Web;

namespace Trion.Web.Services;

/// <summary>
/// A module's website for outside visitors behind nginx (the SDK's <see cref="IPublicSite"/>). The module maps
/// its pages under a prefix and switches the site on here; the host keeps the three values that put it behind
/// the web server (<see cref="GameSiteProxy"/>) in <see cref="InfraTuning"/>, where nginx's configuration is
/// written from: the prefix, where Trion listens on this machine, and the key nginx sends. One site at a time.
/// </summary>
public sealed partial class PluginPublicSiteAdapter(IServer server, IServiceProvider services, ILogger<PluginPublicSiteAdapter> log) : IPublicSite
{
    [GeneratedRegex(@":(\d{1,5})/?$")]
    private static partial Regex AddressPort();

    // Neither is registered on a system Trion manages no web server on
    private IInfraSettings?          Infra => services.GetService<IInfraSettings>();
    private IInfrastructureServices? Web   => services.GetService<IInfrastructureServices>();

    public Task EnableAsync(string prefix, CancellationToken ct = default)
    {
        if (!GameSiteProxy.IsPrefix(prefix))
            throw new ArgumentException("A site's prefix is / and up to 30 small letters, digits or -.", nameof(prefix));
        return ApplyAsync(prefix, ct);
    }

    public Task DisableAsync(CancellationToken ct = default) => ApplyAsync(null, ct);

    public PublicSiteState GetState()
    {
        var web       = Web?.GetStatuses().FirstOrDefault(s => s.Service == InfraService.WebServer);
        var installed = web?.IsInstalled ?? false;
        string? url = null;
        if (installed && Web is { SupportsManagement: true } infra)
        {
            var w    = infra.GetWebServerSettings();
            var name = infra.GetWebServerOptions().ServerName.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault(n => n != "_" && !n.StartsWith('*')) ?? "localhost";
            url = w.EnableHttps ? $"https://{name}{(w.HttpsPort is 443 or 0 ? "" : $":{w.HttpsPort}")}/"
                                : $"http://{name}{(w.HttpPort is 80 or 0 ? "" : $":{w.HttpPort}")}/";
        }
        return new PublicSiteState(installed, web?.IsProcessRunning ?? false, url, ActivePrefix);
    }

    // The prefix nginx hands requests to, or null while no site is on
    private string? ActivePrefix => Infra?.Tuning is { GameSiteReady: true } t ? t.GameSiteActivePrefix : null;

    public bool Accepts(HttpContext context)
    {
        if (Infra?.Tuning is not { GameSiteReady: true } t) return false;
        if (!context.Request.Path.StartsWithSegments(t.GameSiteActivePrefix, StringComparison.Ordinal)) return false;
        var sent = context.Request.Headers[GameSiteProxy.KeyHeader].ToString();
        // The key is hex digits; a header of another length is not it (and FixedTimeEquals wants equal lengths)
        return sent.Length == t.GameSiteKey.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sent), Encoding.ASCII.GetBytes(t.GameSiteKey));
    }

    public string VisitorAddress(HttpContext context) =>
        context.Request.Headers[GameSiteProxy.AddressHeader].ToString() is { Length: > 0 and <= 64 } a ? a : "unknown";

    public bool IsHttps(HttpContext context) =>
        string.Equals(context.Request.Headers[GameSiteProxy.SchemeHeader].ToString(), "https", StringComparison.OrdinalIgnoreCase);

    public string VisitorPath(HttpContext context)
    {
        var path = context.Request.Path;
        if (ActivePrefix is { } prefix && path.StartsWithSegments(prefix, StringComparison.Ordinal, out var rest)) path = rest;
        return path.HasValue ? path.Value! : "/";
    }

    // -- nginx ------------------------------------------------------------------------------

    /// <summary>
    /// Writes the site's state into the web server's configuration: on for <paramref name="prefix"/>, with this
    /// Trion's address and the key, or off (null). nginx takes it at once where it runs.
    /// </summary>
    private async Task ApplyAsync(string? prefix, CancellationToken ct)
    {
        if (Infra is not { } infra) return;
        var t = infra.Tuning;
        t.GameSite = prefix is not null;
        if (prefix is not null)
        {
            t.GameSitePrefix = prefix;
            if (!GameSiteProxy.IsKey(t.GameSiteKey))
                t.GameSiteKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            t.GameSiteUpstream = Upstream() ?? t.GameSiteUpstream;
        }
        infra.Tuning = t;
        infra.Save();

        if (Web is not { SupportsManagement: true } web) return;
        var status = web.GetStatuses().FirstOrDefault(s => s.Service == InfraService.WebServer);
        if (status is not { IsInstalled: true }) return;
        // Saving the options writes nginx's configuration again (Linux: the agent also reloads nginx)
        await web.SaveWebServerOptionsAsync(web.GetWebServerOptions(), ct);
        if (OperatingSystem.IsWindows() && status.IsProcessRunning)
            await web.RestartAsync(InfraService.WebServer, ct);
    }

    /// <summary>
    /// After a start: when Trion now listens somewhere else than nginx was told (another port), nginx is told again.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            if (Infra?.Tuning is not { GameSite: true } t || Upstream() is not { } now || now == t.GameSiteUpstream) return;
            log.LogInformation("Public site: Trion listens on {Now} now (nginx had {Before}); rewriting the web server's configuration", now, t.GameSiteUpstream);
            await ApplyAsync(t.GameSiteActivePrefix, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Public site: could not update the web server's configuration");
        }
    }

    // Where nginx reaches this Trion on the machine itself. HTTPS when Trion has it: a plain request would
    // only be redirected there (UseHttpsRedirection)
    private string? Upstream()
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        string? Port(string scheme) => addresses
            .Where(a => a.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase))
            .Select(a => AddressPort().Match(a)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        return Port("https") is { } tls ? $"https://127.0.0.1:{tls}" : Port("http") is { } plain ? $"http://127.0.0.1:{plain}" : null;
    }
}

/// <summary>Runs <see cref="PluginPublicSiteAdapter.RefreshAsync"/> once Trion listens.</summary>
public sealed class PublicSiteStartup(
    PluginPublicSiteAdapter site, IHostApplicationLifetime lifetime, Trion.Core.Abstractions.Settings.ISettingsRepository settings) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        RemoveOldSiteFiles();
        await CarryOverAsync(stoppingToken);
        var started = new TaskCompletionSource();
        await using var _ = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);
        await site.RefreshAsync(stoppingToken);
    }

    // Until 0.5.0.48 Trion carried the game website's stylesheet in its own wwwroot/gamesite. An update on Windows
    // replaces files but removes none, so that file stayed, and since Trion answers a file of its wwwroot before
    // any module, visitors kept getting the old stylesheet under the module's new pages.
    private static void RemoveOldSiteFiles()
    {
        try
        {
            var old = Path.Combine(AppContext.BaseDirectory, "wwwroot", "gamesite");
            if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start
        }
    }

    // Until 0.5.0.48 the game website was part of Trion and kept its options under "gamesite:settings". It is the
    // Web Server module's now (its key "web-server.game-website"): what the owner had set goes there once, so the
    // site stays on, with its texts, after the update. The old key is removed with it.
    private async Task CarryOverAsync(CancellationToken ct)
    {
        const string before = "gamesite:settings", now = "module:web-server.game-website";
        try
        {
            if (await settings.GetAsync<System.Text.Json.JsonElement?>(before, ct) is not { ValueKind: System.Text.Json.JsonValueKind.Object } old) return;
            if (await settings.GetAsync<System.Text.Json.JsonElement?>(now, ct) is null) await settings.SetAsync(now, old, ct);
            await settings.DeleteAsync(before, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The owner saves the Game website page again: nothing else is lost
        }
    }
}
