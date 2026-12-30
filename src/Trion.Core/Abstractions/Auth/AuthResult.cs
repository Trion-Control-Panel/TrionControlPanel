namespace Trion.Core.Abstractions.Auth;

public sealed record AuthResult(
    bool Success,
    string? Username,
    int GmLevel,
    string? FailureReason)
{
    /// <summary>Password accepted; a second factor is needed. Finish with CompleteTwoFactorAsync.</summary>
    public bool    RequiresTwoFactor { get; init; }
    public string? ChallengeToken    { get; init; }
    /// <summary>"totp" (authenticator app) or "email" (code sent by mail).</summary>
    public string? TwoFactorType     { get; init; }

    public static AuthResult Ok(string username, int gmLevel) =>
        new(true, username, gmLevel, null);

    public static AuthResult Fail(string reason) =>
        new(false, null, 0, reason);

    public static AuthResult TwoFactor(string challengeToken, string type) =>
        new(false, null, 0, null) { RequiresTwoFactor = true, ChallengeToken = challengeToken, TwoFactorType = type };
}
