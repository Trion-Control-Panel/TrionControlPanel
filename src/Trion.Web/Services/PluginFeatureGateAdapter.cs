using CoreServices = Trion.Core.Abstractions.Services;
using SdkEmulator = Trion.Plugins.Sdk.Emulator;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="CoreServices.IFeatureGate"/> to plugins through
/// the stable <see cref="SdkEmulator.IFeatureGate"/> contract.
/// </summary>
public sealed class PluginFeatureGateAdapter : SdkEmulator.IFeatureGate
{
    private readonly CoreServices.IFeatureGate _inner;

    public PluginFeatureGateAdapter(CoreServices.IFeatureGate inner) => _inner = inner;

    public bool IsEnabled(SdkEmulator.TrionFeature feature) => _inner.IsEnabled(Map(feature));

    private static CoreServices.TrionFeature Map(SdkEmulator.TrionFeature feature) => feature switch
    {
        SdkEmulator.TrionFeature.EmulatorInstaller     => CoreServices.TrionFeature.EmulatorInstaller,
        SdkEmulator.TrionFeature.ClientDataExtractor    => CoreServices.TrionFeature.ClientDataExtractor,
        SdkEmulator.TrionFeature.CsvExport              => CoreServices.TrionFeature.CsvExport,
        SdkEmulator.TrionFeature.CloudBackup            => CoreServices.TrionFeature.CloudBackup,
        SdkEmulator.TrionFeature.AutoUpdater            => CoreServices.TrionFeature.AutoUpdater,
        _                                                => throw new ArgumentOutOfRangeException(nameof(feature)),
    };
}
