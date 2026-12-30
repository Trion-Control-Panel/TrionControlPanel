namespace Trion.Core.Constants;

/// <summary>
/// Which Phoenix this install talks to: the live one (Phoenix:Host) or the beta
/// backend, a separate Phoenix for testing the whole system before a
/// release. Chosen by the install's configuration only (Phoenix:Host, or Phoenix:Backend = "beta" and
/// Phoenix:BetaHost, in appsettings or the environment; see docs/SETUP.md), applied at startup (<see cref="Use"/>): there is no
/// option for it in the UI, users get test builds through the beta channel. Every Phoenix call reads <see cref="Host"/>,
/// and the Phoenix keys are kept per backend (<see cref="KeySuffix"/>), so the two never mix.
/// </summary>
public static class PhoenixBackend
{
    public const string Live = "live";
    public const string Beta = "beta";

    /// <summary>Default address of the beta backend: none, set Phoenix:BetaHost in appsettings.</summary>
    public const string DefaultBetaHost = "";

    public static string Host { get; private set; } = ExternalLinks.ApiDefaultHost;

    public static bool IsBeta { get; private set; }

    /// <summary>False while no Phoenix address is set: every Phoenix call then fails as if the server were offline.</summary>
    public static bool IsConfigured => !Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase);

    /// <summary>Appended to the names under which Phoenix keys are stored ("" live, "_beta" beta).</summary>
    public static string KeySuffix => IsBeta ? "_beta" : "";

    public static void Use(string? backend, string? betaHost, string? host = null)
    {
        IsBeta = backend == Beta;
        var chosen = IsBeta ? (string.IsNullOrWhiteSpace(betaHost) ? DefaultBetaHost : betaHost) : host;
        Host = string.IsNullOrWhiteSpace(chosen) ? ExternalLinks.ApiDefaultHost : chosen.Trim().TrimEnd('/');
    }
}
