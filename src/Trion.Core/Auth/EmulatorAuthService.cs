using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Trion.Core.Abstractions.Auth;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Logging;
using Trion.Core.Setup;

namespace Trion.Core.Auth;

public sealed class EmulatorAuthService : IEmulatorAuthService
{
    private const string LockoutKeyPrefix = "lockout:";
    private const string FailCountPrefix  = "failcount:";

    // Phoenix's emailed codes are valid for 10 minutes
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(10);

    // 2FA challenges started by AuthenticateAsync, by Phoenix challenge token
    private readonly ConcurrentDictionary<string, PendingChallenge> _challenges = new();

    private readonly ISettingsRepository                  _settings;
    private readonly PhoenixIdentityService               _phoenixIdentity;
    private readonly AuditLogger                          _audit;
    private readonly IOptionsMonitor<EmulatorAuthOptions> _opts;
    private readonly SignInGuard                          _guard;
    private readonly ILogger                              _log;

    public EmulatorAuthService(
        ISettingsRepository                  settings,
        AuditLogger                          audit,
        IOptionsMonitor<EmulatorAuthOptions> opts,
        PhoenixIdentityService               phoenixIdentity,
        TrionLogger                          trionLogger,
        SignInGuard?                         guard = null)
    {
        _settings        = settings;
        _phoenixIdentity = phoenixIdentity;
        _audit    = audit;
        _opts     = opts;
        _guard    = guard ?? new SignInGuard(null);
        _log      = trionLogger.CreateLogger(nameof(EmulatorAuthService));
    }

    public async Task<AuthResult> AuthenticateAsync(
        string username,
        string password,
        string ip = "",
        CancellationToken ct = default)
    {
        var lower = username.ToLowerInvariant();

        // -- Address check: too many failures from there, whatever the name -----
        if (AddressBlocked(username, ip) is { } refused)
            return refused;

        // -- Lockout check -----------------------------------------------------
        var lockoutKey    = LockoutKeyPrefix + lower;
        var lockoutExpiry = await _settings.GetAsync<DateTimeOffset?>(lockoutKey, ct);
        if (lockoutExpiry.HasValue && lockoutExpiry.Value > DateTimeOffset.UtcNow)
        {
            var remaining = lockoutExpiry.Value - DateTimeOffset.UtcNow;
            RecordFailure(username, "locked", ip);
            _guard.RecordFailure(ip, username, _opts.CurrentValue);
            return AuthResult.Fail($"Account locked. Try again in {(int)remaining.TotalMinutes + 1} minute(s).");
        }

        // -- Who may sign in --------------------------------------------------
        // The owner: checked live against Phoenix ("phoenix_api") or with the local
        // password. A local install also accepts the Phoenix account linked to it (with
        // Phoenix's 2FA: TOTP, or an emailed code when the account has none).
        var ownerUsername = await _settings.GetAsync<string>("bootstrap_username", ct);
        var accountType   = await _settings.GetAsync<string>(SetupKeys.AccountType, ct);
        var phoenixUser   = accountType == "phoenix_api"
            ? ownerUsername
            : await _phoenixIdentity.GetLinkedUsernameAsync(ct);

        var isLocalOwner = accountType != "phoenix_api" &&
                           ownerUsername is not null &&
                           ownerUsername.Equals(username, StringComparison.OrdinalIgnoreCase);
        var isPhoenix    = !string.IsNullOrEmpty(phoenixUser) &&
                           phoenixUser.Equals(username, StringComparison.OrdinalIgnoreCase);

        // A name that is also the linked Phoenix account always goes through Phoenix, so
        // its 2FA can't be skipped with the local password; that is only the way in
        // while Phoenix can't be reached.
        if (isLocalOwner && !isPhoenix && await BootstrapAccount.ValidateAsync(_settings, username, password, ct))
            return await LocalSuccess(lower, username, ip, ct);

        // A name nobody signs in with: counted per address only, so made-up names leave no
        // lockout rows in the settings
        if (!isPhoenix)
            return await Fail(lower, username, ip, "Invalid username or password.", ct, countForAccount: isLocalOwner);

        // Live verification against the Flying-Phoenix API (stores the device key on success)
        var result = await _phoenixIdentity.LoginAsync(phoenixUser!, password, ct);
        if (result.Unreachable && isLocalOwner &&
            await BootstrapAccount.ValidateAsync(_settings, username, password, ct))
            return await LocalSuccess(lower, username, ip, ct);
        if (result.RequiresTwoFactor)
        {
            PruneChallenges();
            _challenges[result.ChallengeToken!] = new PendingChallenge(phoenixUser!, DateTimeOffset.UtcNow.Add(ChallengeLifetime));
            return AuthResult.TwoFactor(result.ChallengeToken!, result.TwoFactorType ?? "email");
        }
        if (result.Success)
            return await PhoenixSuccess(lower, phoenixUser!, ip, ct);

        // Phoenix could not be asked (down, or in maintenance): that says nothing about the password, so it is
        // noted but counts neither towards the account's lock nor against the address
        if (result.Unreachable)
        {
            RecordFailure(username, result.Error ?? "Phoenix did not answer.", ip);
            return AuthResult.Fail(result.Error ?? "Flying Phoenix cannot be reached right now. Please try again in a few minutes.");
        }

        return await Fail(lower, username, ip, result.Error ?? "Phoenix API verification failed.", ct);
    }

    // Local account -- BCrypt hash comparison
    private async Task<AuthResult> LocalSuccess(string lower, string username, string ip, CancellationToken ct)
    {
        await ClearFailCount(lower, ct);
        _guard.RecordSuccess(ip);
        _audit.Record(new AuditEvent(
            Timestamp: DateTimeOffset.UtcNow,
            Username:  username,
            IpAddress: ip.Length > 0 ? ip : "internal",
            Action:    AuditAction.LoginSuccess,
            Result:    "bootstrap",
            Detail:    null));
        return AuthResult.Ok(username, gmLevel: 3);
    }

    // -- Failure tracking ------------------------------------------------------

    private async Task<AuthResult> Fail(
        string lower, string username, string ip, string reason, CancellationToken ct, bool countForAccount = true)
    {
        RecordFailure(username, reason, ip);

        var opts = _opts.CurrentValue;
        if (_guard.RecordFailure(ip, username, opts))
        {
            _audit.Record(new AuditEvent(DateTimeOffset.UtcNow, username, ip, AuditAction.LoginLockout, "address", null));
            return AuthResult.Fail(AddressMessage(opts.AddressLockoutDuration));
        }
        if (!countForAccount)
            return AuthResult.Fail(reason);

        var failKey   = FailCountPrefix + lower;
        var failCount = (await _settings.GetAsync<int>(failKey, ct)) + 1;
        await _settings.SetAsync(failKey, failCount, ct);

        if (failCount >= opts.MaxFailedAttempts)
        {
            var expiry = DateTimeOffset.UtcNow.Add(opts.LockoutDuration);
            await _settings.SetAsync(LockoutKeyPrefix + lower, expiry, ct);
            await _settings.DeleteAsync(failKey, ct);
            return AuthResult.Fail(
                $"Too many failed attempts. Account locked for {(int)opts.LockoutDuration.TotalMinutes} minute(s).");
        }

        return AuthResult.Fail(reason);
    }

    /// <summary>The refusal while <paramref name="ip"/> is blocked; null when it may try.</summary>
    private AuthResult? AddressBlocked(string username, string ip)
    {
        var opts = _opts.CurrentValue;
        if (_guard.BlockedFor(ip, opts) is not { } left) return null;
        RecordFailure(username, "address blocked", ip);
        _guard.RecordFailure(ip, username, opts);
        return AuthResult.Fail(AddressMessage(left));
    }

    private static string AddressMessage(TimeSpan left) =>
        $"Too many failed sign-ins from your address. Try again in {(int)left.TotalMinutes + 1} minute(s).";

    private async Task ClearFailCount(string lower, CancellationToken ct)
    {
        await _settings.DeleteAsync(FailCountPrefix + lower, ct);
        await _settings.DeleteAsync(LockoutKeyPrefix + lower, ct);
    }

    private void RecordFailure(string username, string reason, string ip)
    {
        _audit.Record(new AuditEvent(
            Timestamp: DateTimeOffset.UtcNow,
            Username:  username,
            IpAddress: ip.Length > 0 ? ip : "internal",
            Action:    AuditAction.LoginFailure,
            Result:    "failure",
            Detail:    reason));
    }

    // -- Phoenix two-factor step ---------------------------------------------------

    public async Task<AuthResult> CompleteTwoFactorAsync(
        string challengeToken,
        string code,
        string ip = "",
        CancellationToken ct = default)
    {
        // Only challenges this service started can be completed, and only once
        PruneChallenges();
        if (!_challenges.TryRemove(challengeToken, out var pending))
            return AuthResult.Fail("This sign-in has expired. Enter your password again.");

        var lower = pending.Username.ToLowerInvariant();

        if (AddressBlocked(pending.Username, ip) is { } refused)
            return refused;

        var lockoutExpiry = await _settings.GetAsync<DateTimeOffset?>(LockoutKeyPrefix + lower, ct);
        if (lockoutExpiry.HasValue && lockoutExpiry.Value > DateTimeOffset.UtcNow)
        {
            RecordFailure(pending.Username, "locked", ip);
            return AuthResult.Fail("Account locked. Try again later.");
        }

        var result = await _phoenixIdentity.VerifyTwoFactorAsync(challengeToken, code, ct);

        if (result.Success)
        {
            // The account that passed 2FA must be the owner account this Trion is linked to
            if (!string.Equals(result.Username, pending.Username, StringComparison.OrdinalIgnoreCase))
                return await Fail(lower, pending.Username, ip, "This Phoenix account is not the owner of this Trion.", ct);

            return await PhoenixSuccess(lower, pending.Username, ip, ct);
        }

        // Phoenix allows retrying the same challenge after a wrong code
        if (result.Error is not null && result.Error.Contains("Invalid or expired code", StringComparison.OrdinalIgnoreCase))
            _challenges[challengeToken] = pending;

        return await Fail(lower, pending.Username, ip, result.Error ?? "Verification failed.", ct);
    }

    private async Task<AuthResult> PhoenixSuccess(string lower, string username, string ip, CancellationToken ct)
    {
        await ClearFailCount(lower, ct);
        _guard.RecordSuccess(ip);
        _audit.Record(new AuditEvent(
            Timestamp: DateTimeOffset.UtcNow,
            Username:  username,
            IpAddress: ip.Length > 0 ? ip : "internal",
            Action:    AuditAction.LoginSuccess,
            Result:    "phoenix_api",
            Detail:    null));
        return AuthResult.Ok(username, gmLevel: 3);
    }

    private void PruneChallenges()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (token, c) in _challenges)
            if (c.ExpiresAt <= now)
                _challenges.TryRemove(token, out _);
    }

    private sealed record PendingChallenge(string Username, DateTimeOffset ExpiresAt);
}
