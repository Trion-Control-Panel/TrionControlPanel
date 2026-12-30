namespace Trion.Plugins.Sdk.Emulator;

public enum TrionFeature
{
    EmulatorInstaller,
    ClientDataExtractor,
    CsvExport,
    CloudBackup,
    AutoUpdater,
}

/// <summary>Read access to the host's licence-tier feature gate.</summary>
public interface IFeatureGate
{
    bool IsEnabled(TrionFeature feature);
}
