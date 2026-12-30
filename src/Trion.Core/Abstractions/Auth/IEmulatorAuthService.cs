namespace Trion.Core.Abstractions.Auth;

public interface IEmulatorAuthService
{
    Task<AuthResult> AuthenticateAsync(
        string username,
        string password,
        string ip = "",
        CancellationToken ct = default);

    /// <summary>Second step after <see cref="AuthenticateAsync"/> returned <see cref="AuthResult.RequiresTwoFactor"/>.</summary>
    Task<AuthResult> CompleteTwoFactorAsync(
        string challengeToken,
        string code,
        string ip = "",
        CancellationToken ct = default);
}
