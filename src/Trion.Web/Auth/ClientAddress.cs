namespace Trion.Web.Auth;

/// <summary>
/// The address of the browser this circuit belongs to. An interactive component has no
/// HttpContext, so App.razor reads it from the page request and hands it to Routes, which
/// sets it here (the parameter is protected like every server component's, so a browser
/// cannot change it). The login page passes it on for the per-address limit and signin.log.
/// Connection.RemoteIpAddress only: X-Forwarded-For is not trusted without a known proxy.
/// </summary>
public sealed class ClientAddress
{
    /// <summary>"203.0.113.7"; empty while unknown.</summary>
    public string Ip { get; set; } = "";
}
