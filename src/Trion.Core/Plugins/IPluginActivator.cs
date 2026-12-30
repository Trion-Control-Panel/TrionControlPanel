namespace Trion.Core.Plugins;

/// <summary>
/// Turns an installed module on or off while Trion runs: loads its DLL, adds its pages,
/// side-panel items, endpoints and background work, and takes them away again.
/// Implemented by the host (Trion.Web's ModuleRuntime).
/// </summary>
public interface IPluginActivator
{
    /// <summary>Loads the DLL and activates it. Null when it is live; else why it needs a restart.</summary>
    string? Activate(string dllPath);

    /// <summary>Deactivates and unloads the DLL, so its file can be replaced or deleted.</summary>
    void Deactivate(string dllPath);
}
