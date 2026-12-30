using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Trion.Core.Abstractions.Auth;
using Trion.Core.Auth;

namespace Trion.Web.Api;

public static class AuthEndpoints
{
    private const string RefreshCookieName = "trion_refresh";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth")
            .WithTags("Auth");

        group.MapPost("/login", Login)
            .WithName("Login")
            .WithSummary("Authenticate with emulator credentials and receive a JWT.")
            .RequireRateLimiting("auth")
            .AllowAnonymous();

        group.MapPost("/verify-2fa", VerifyTwoFactor)
            .WithName("VerifyTwoFactor")
            .WithSummary("Complete a login that answered 202 with a Phoenix 2FA challenge.")
            .RequireRateLimiting("auth")
            .AllowAnonymous();

        group.MapPost("/refresh", Refresh)
            .WithName("RefreshToken")
            .WithSummary("Exchange the refresh cookie for a new access token.")
            .AllowAnonymous();

        group.MapPost("/revoke", Revoke)
            .WithName("RevokeToken")
            .WithSummary("Revoke the current refresh token and clear the cookie.")
            .RequireAuthorization();

        return app;
    }

    // -- POST /api/auth/login ----------------------------------------------

    private static async Task<Results<Ok<LoginResponse>, Accepted<TwoFactorChallenge>, UnauthorizedHttpResult, BadRequest<string>>> Login(
        [FromBody] LoginRequest      request,
        HttpContext                  ctx,
        EmulatorAuthService          authService,
        TokenService                 tokenService,
        CancellationToken            ct)
    {
        if (string.IsNullOrWhiteSpace(request.Username) ||
            string.IsNullOrWhiteSpace(request.Password))
            return TypedResults.BadRequest("Username and password are required.");

        var ip = GetClientIp(ctx);

        var authResult = await authService.AuthenticateAsync(
            request.Username, request.Password, ip, ct);

        return await IssueOrChallengeAsync(authResult, ctx, tokenService, ip, ct);
    }

    // -- POST /api/auth/verify-2fa -----------------------------------------

    private static async Task<Results<Ok<LoginResponse>, Accepted<TwoFactorChallenge>, UnauthorizedHttpResult, BadRequest<string>>> VerifyTwoFactor(
        [FromBody] VerifyTwoFactorRequest request,
        HttpContext                       ctx,
        EmulatorAuthService               authService,
        TokenService                      tokenService,
        CancellationToken                 ct)
    {
        if (string.IsNullOrWhiteSpace(request.ChallengeToken) || string.IsNullOrWhiteSpace(request.Code))
            return TypedResults.BadRequest("Challenge token and code are required.");

        var ip         = GetClientIp(ctx);
        var authResult = await authService.CompleteTwoFactorAsync(request.ChallengeToken, request.Code, ip, ct);

        return await IssueOrChallengeAsync(authResult, ctx, tokenService, ip, ct);
    }

    private static async Task<Results<Ok<LoginResponse>, Accepted<TwoFactorChallenge>, UnauthorizedHttpResult, BadRequest<string>>> IssueOrChallengeAsync(
        AuthResult authResult, HttpContext ctx, TokenService tokenService, string ip, CancellationToken ct)
    {
        if (authResult.RequiresTwoFactor)
            return TypedResults.Accepted((string?)null,
                new TwoFactorChallenge(true, authResult.ChallengeToken!, authResult.TwoFactorType ?? "email"));

        if (!authResult.Success)
            return TypedResults.Unauthorized();

        var user = new AuthenticatedUser(authResult.Username!, authResult.GmLevel, ip);
        var tokens = await tokenService.IssueTokensAsync(user, ct);

        SetRefreshCookie(ctx, tokens.RefreshToken);
        SetNoCacheHeaders(ctx);

        return TypedResults.Ok(new LoginResponse(tokens.AccessToken, tokens.ExpiresIn));
    }

    // -- POST /api/auth/refresh --------------------------------------------

    private static async Task<Results<Ok<LoginResponse>, UnauthorizedHttpResult>> Refresh(
        HttpContext  ctx,
        TokenService tokenService,
        CancellationToken ct)
    {
        var rawRefresh = ctx.Request.Cookies[RefreshCookieName];
        if (string.IsNullOrEmpty(rawRefresh))
            return TypedResults.Unauthorized();

        var ip     = GetClientIp(ctx);
        var tokens = await tokenService.RefreshAsync(rawRefresh, ip, ct);

        if (tokens is null)
            return TypedResults.Unauthorized();

        SetRefreshCookie(ctx, tokens.RefreshToken);
        SetNoCacheHeaders(ctx);

        return TypedResults.Ok(new LoginResponse(tokens.AccessToken, tokens.ExpiresIn));
    }

    // -- POST /api/auth/revoke ---------------------------------------------

    private static async Task<Ok> Revoke(
        HttpContext  ctx,
        TokenService tokenService,
        CancellationToken ct)
    {
        var rawRefresh = ctx.Request.Cookies[RefreshCookieName];
        if (!string.IsNullOrEmpty(rawRefresh))
            await tokenService.RevokeAsync(rawRefresh, ct);

        ClearRefreshCookie(ctx);
        SetNoCacheHeaders(ctx);
        return TypedResults.Ok();
    }

    // -- Helpers -----------------------------------------------------------

    private static void SetRefreshCookie(HttpContext ctx, string value)
    {
        ctx.Response.Cookies.Append(RefreshCookieName, value, new CookieOptions
        {
            HttpOnly  = true,
            Secure    = true,
            SameSite  = SameSiteMode.Strict,
            Expires   = DateTimeOffset.UtcNow.AddDays(30),
            Path      = "/api/auth"
        });
    }

    private static void ClearRefreshCookie(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(RefreshCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure   = true,
            SameSite = SameSiteMode.Strict,
            Path     = "/api/auth"
        });
    }

    private static void SetNoCacheHeaders(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma       = "no-cache";
    }

    private static string GetClientIp(HttpContext ctx)
    {
        // Use RemoteIpAddress only -- X-Forwarded-For is not trusted without a configured proxy.
        // If the app runs behind a reverse proxy, enable UseForwardedHeaders with KnownProxies
        // in Program.cs instead of reading the header manually.
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}

// -- Request / Response DTOs -----------------------------------------------

public sealed record LoginRequest(
    string Username,
    string Password);

public sealed record VerifyTwoFactorRequest(
    string ChallengeToken,
    string Code);

/// <summary>202 body from /api/auth/login when the Phoenix account needs a second factor.</summary>
public sealed record TwoFactorChallenge(
    bool   RequiresTwoFactor,
    string ChallengeToken,
    string Type);

public sealed record LoginResponse(
    string AccessToken,
    int    ExpiresIn);
