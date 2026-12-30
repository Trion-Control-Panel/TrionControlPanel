namespace Trion.Core.Services.Repack;

public sealed record RepackInstallProgress(
    string Phase,       // "Downloading" | "Verifying" | "Extracting" | "Setting up databases" | "Done"
    int    Percent,
    double SpeedMbps,
    string StatusText,
    bool   IsError = false);
