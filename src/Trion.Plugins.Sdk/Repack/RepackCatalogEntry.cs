namespace Trion.Plugins.Sdk.Repack;

/// <summary>One catalog entry from the host's repack catalog (Phoenix-backed).</summary>
public sealed record RepackCatalogEntry(
    string  Slug,
    string  Name,
    string  EmulatorId,
    string  EmulatorName,
    string  Expansion,
    string  AccessType,
    string  Branch,
    string  ServerExecutable,
    string  AuthExecutable,
    string  Version,
    string? DownloadUrl,
    int     DownloadCount);
