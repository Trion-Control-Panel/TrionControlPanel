namespace Trion.Core.Services.Update;

public sealed record UpdateProgress(
    string Phase,       // "Downloading" | "Staged" | "Restarting" | "Failed"
    int    Percent,
    string StatusText,
    bool   IsError = false);
