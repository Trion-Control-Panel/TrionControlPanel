using Trion.Core.Services.Update;

namespace Trion.Web.Services;

/// <summary>A module with a newer version in the catalog.</summary>
public sealed record ModuleUpdateInfo(string Slug, string Name, string? InstalledVersion, string NewVersion, bool Compatible);

/// <summary>
/// Latest results of the update checks, shared by the background workers, the
/// Settings → Updates tab, Installed Modules and the nav badge.
/// </summary>
public sealed class UpdateStatusService
{
    public TrionWebRelease?                TrionRelease     { get; private set; }
    public DateTimeOffset?                 TrionCheckedAt   { get; private set; }
    public string?                         TrionError       { get; private set; }
    public IReadOnlyList<ModuleUpdateInfo> ModuleUpdates    { get; private set; } = [];
    public DateTimeOffset?                 ModulesCheckedAt { get; private set; }

    public bool TrionUpdateAvailable => TrionRelease is not null;
    public int  UpdateCount          => (TrionUpdateAvailable ? 1 : 0) + ModuleUpdates.Count;

    public event Action? Changed;

    public void SetTrion(TrionWebRelease? newerRelease, string? error)
    {
        TrionRelease   = newerRelease;
        TrionError     = error;
        TrionCheckedAt = DateTimeOffset.Now;
        Changed?.Invoke();
    }

    public void SetModules(IReadOnlyList<ModuleUpdateInfo> updates)
    {
        ModuleUpdates    = updates;
        ModulesCheckedAt = DateTimeOffset.Now;
        Changed?.Invoke();
    }

    /// <summary>Drops a module from the list once it has been updated.</summary>
    public void ModuleUpdated(string slug)
    {
        ModuleUpdates = [.. ModuleUpdates.Where(u => !u.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase))];
        Changed?.Invoke();
    }
}
