namespace Trion.Plugins.Sdk.Ddns;

public interface IDdnsUpdater
{
    /// <summary>Sends this machine's public address to the provider now ("Update now"), also when it has it already.</summary>
    Task UpdateNowAsync(CancellationToken ct = default);
    Task<DdnsUpdateResult?> GetLastResultAsync();
}
