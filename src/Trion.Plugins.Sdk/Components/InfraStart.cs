using MudBlazor;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Localization;

namespace Trion.Plugins.Sdk.Components;

/// <summary>
/// Start for a bundled service with the question a module must ask first: when a copy of its program already runs
/// without Trion (<see cref="IInfrastructureServices.FindUnmanaged"/>), the person chooses to adopt it or to stop it
/// and start Trion's (<see cref="UnmanagedProcessDialog"/>). Every Start button for MySQL or the web server uses
/// this, so the question is the same everywhere. SDK 2.13.
/// </summary>
public static class InfraStart
{
    /// <summary>Starts the service, adopts or replaces a running copy as chosen. False when the person cancelled.</summary>
    public static async Task<bool> StartAsync(IInfrastructureServices infra, IDialogService dialogs, InfraService service,
        CancellationToken ct = default)
    {
        var found = infra.FindUnmanaged(service);
        if (found is null)
        {
            await infra.StartAsync(service, ct);
            return true;
        }

        var name = service == InfraService.Database ? "MySQL" : "nginx";
        var parameters = new DialogParameters<UnmanagedProcessDialog>
        {
            { d => d.Process, found },
            { d => d.Service, name },
        };
        var dialog = await dialogs.ShowAsync<UnmanagedProcessDialog>(SdkText.T("{0} is already running", name), parameters,
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        var result = await dialog.Result;
        if (result is null || result.Canceled) return false;

        if (result.Data as string == "replace") await infra.ReplaceAsync(service, found.ProcessId, ct);
        else                                     await infra.AdoptAsync(service, found.ProcessId, ct);
        return true;
    }
}
