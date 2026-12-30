namespace Trion.Core.Constants;

/// <summary>
/// Links that come from outside (Phoenix's news, changelogs, the support page) end up as an
/// <c>href</c> in the panel. Only a real web address may: <c>javascript:</c>, <c>data:</c> and
/// the like would run in the signed-in owner's page.
/// </summary>
public static class WebLink
{
    /// <summary>The address when it is an absolute http(s) one, else null.</summary>
    public static string? Safe(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : null;
}
