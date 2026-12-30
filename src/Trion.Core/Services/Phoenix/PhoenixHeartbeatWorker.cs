using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Plugins;
using Trion.Plugins.Sdk.Platform;

namespace Trion.Core.Services.Phoenix;

/// <summary>
/// Tells Phoenix every 90 seconds that this install is online, with its version, system and store modules
/// (Phoenix's admin dashboard counts installs by version) -- the Trion.Web counterpart of Trion.Desktop's
/// HeartbeatService. Only the random install UUID identifies it, no personal data. Its answer also tells
/// <see cref="PhoenixMaintenance"/> whether Phoenix is in maintenance. Disable with
/// <c>Phoenix:Heartbeat=false</c> in appsettings.json.
/// </summary>
public sealed class PhoenixHeartbeatWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(90);

    private readonly PhoenixIdentityService _identity;
    private readonly IServiceProvider       _services;
    private readonly HttpClient             _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public PhoenixHeartbeatWorker(PhoenixIdentityService identity, IServiceProvider services)
    {
        _identity = identity;
        _services = services;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Let startup finish before the first ping
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);

            using var timer = new PeriodicTimer(Interval);
            do
            {
                await PingAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private async Task PingAsync(CancellationToken ct)
    {
        try
        {
            var modules = _services.GetService<PluginInstaller>()?.Installed()
                .GroupBy(m => m.Slug, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Version) ?? new Dictionary<string, string>();
            var body = new
            {
                install_id = await _identity.GetInstallUuidAsync(ct),
                version    = HostPlatform.TrionVersion,
                os         = HostPlatform.OsName,
                platform   = OperatingSystem.IsWindows() ? "windows" : "linux",
                modules,
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.Heartbeat))
            {
                Content = JsonContent.Create(body),
            };
            await _identity.AddKeyAsync(req, ct);
            using var answer = await _http.SendAsync(req, ct);
            // The answer also says whether Phoenix is in maintenance (the banner on every page)
            if (_services.GetService<PhoenixMaintenance>() is { } maintenance) await maintenance.ObserveAsync(answer, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Fire-and-forget -- never surface heartbeat failures
        }
    }
}
