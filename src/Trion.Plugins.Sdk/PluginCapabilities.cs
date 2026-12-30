namespace Trion.Plugins.Sdk;

/// <summary>
/// Well-known capability names a plugin can declare via
/// <see cref="ITrionPlugin.RequiredCapabilities"/>. The host only starts the
/// background work behind a capability when at least one loaded (and, under
/// strict mode, approved) plugin declares it -- e.g. skip installing the DDNS
/// plugin and the DDNS polling worker never starts.
/// </summary>
public static class PluginCapabilities
{
    /// <summary>Backs the DDNS polling worker that keeps a dynamic DNS record updated.</summary>
    public const string Ddns = "ddns";

    /// <summary>
    /// Backs the emulator process orchestrator's background health-check /
    /// auto-restart-on-crash loop for profiles started through it.
    /// </summary>
    public const string ServerOrchestration = "server-orchestration";
}
