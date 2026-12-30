namespace Trion.Plugins.Sdk.Repack;

public sealed record RepackInstallProgress(
    string Phase,       // "Downloading" | "Verifying" | "Extracting" | "Setting up databases" | "Done" | "Failed"
    int    Percent,
    double SpeedMbps,
    string StatusText,
    bool   IsError = false);
