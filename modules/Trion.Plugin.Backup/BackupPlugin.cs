using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugin.Backup.Services;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Backup;

/// <summary>
/// "Backup" module: the game servers' databases and configuration files as one backup file, made by hand or on
/// a schedule, encrypted with a passphrase when wanted, and sent to as many destinations as are set up: a folder,
/// an S3 bucket (Amazon's or any storage that speaks its protocol), a WebDAV server, or a second MySQL server
/// that gets the databases themselves. A backup is checked part by part before anything is restored from it.
/// </summary>
public sealed class BackupPlugin : ITrionPlugin
{
    public string Name        => "Backup";
    public string Version     => typeof(BackupPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Backs up your game servers' databases and configuration files, by hand or on a schedule, encrypted if you like, to a folder, an S3 bucket, a WebDAV server or a second MySQL server, and restores them after checking them.";
    public string Author      => "Trion";
    public string Slug        => "backup";

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        services.AddSingleton<BackupService>();

        navRegistry.Register(new PluginNavItem("Backup", "backup", Icons.Material.Filled.Backup, Order: 70));
        navRegistry.RegisterNotificationTopic(new PluginNotificationTopic(
            BackupService.FailedTopic, "Backup failed", "A backup could not be made or could not be sent to a destination."));
        navRegistry.RegisterBackgroundTask(new PluginBackgroundTask("Backup schedule", async (host, ct) =>
        {
            var backups = host.GetRequiredService<BackupService>();
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                try { await backups.TickAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException) { /* the next minute tries again */ }
            }
        }));
    }
}
