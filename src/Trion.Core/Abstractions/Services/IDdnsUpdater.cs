namespace Trion.Core.Abstractions.Services;

public interface IDdnsUpdater
{
    /// <summary>The background update: the provider is asked only when the address changed (or once a day).</summary>
    Task UpdateNowAsync(CancellationToken ct = default);

    /// <summary>Sends the address now, also when the provider has it already ("Update now").</summary>
    Task ForceUpdateAsync(CancellationToken ct = default) => UpdateNowAsync(ct);

    Task<DdnsUpdateResult?> GetLastResultAsync();
}
