using Trion.Core.Infrastructure.Certificates;

namespace Trion.Web.Services;

/// <summary>Renews a Let's Encrypt certificate 30 days before it expires: checks shortly after start, then daily.</summary>
public sealed class CertificateRenewalWorker(CertificateManager certificates) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), ct);
            while (!ct.IsCancellationRequested)
            {
                await certificates.RenewIfDueAsync(ct);
                await Task.Delay(TimeSpan.FromHours(24), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // stopping
        }
    }
}
