namespace Trion.Plugins.Sdk;

/// <summary>
/// Read access to the host's shared string resources. Plugins that want to
/// localize their own UI can inject this and either look up host-defined keys
/// or fall back to hardcoded strings for keys they own.
/// </summary>
public interface IGlobalLocalizer
{
    string this[string key] { get; }
}
