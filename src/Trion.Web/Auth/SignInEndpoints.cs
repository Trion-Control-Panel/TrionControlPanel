using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Trion.Web.Auth;

/// <summary>
/// Sets and clears the sign-in cookie for the browser UI (the /api routes use JWTs instead).
/// Every page and endpoint requires it; see the authentication setup in Program.cs.
/// </summary>
public static class SignInEndpoints
{
    public static IEndpointRouteBuilder MapSignInEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /auth/signin?ticket=...&returnUrl=... -- redeems the login page's ticket
        app.MapGet("/auth/signin", async (HttpContext ctx, SignInTickets tickets, string? ticket, string? returnUrl) =>
        {
            var user = tickets.Redeem(ticket);
            if (user is null) return Results.Redirect("/login");

            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, user.Username),
                new Claim("gm_level", user.GmLevel.ToString()),
            ], CookieAuthenticationDefaults.AuthenticationScheme);

            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true });
            return Results.LocalRedirect(SafeReturnUrl(returnUrl));
        }).AllowAnonymous();

        // GET /auth/signout -- clears the cookie
        app.MapGet("/auth/signout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        }).AllowAnonymous();

        return app;
    }

    /// <summary>Only a path on this site ("/modules"), never another host ("//evil", "https://...").</summary>
    public static string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') &&
        !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\") && !returnUrl.StartsWith("/auth/")
            ? returnUrl
            : "/";
}
