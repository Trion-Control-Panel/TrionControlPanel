using System.Collections.Concurrent;
using System.Security.Cryptography;
using Trion.Core.Abstractions.Auth;

namespace Trion.Web.Auth;

/// <summary>
/// Hands a sign-in from the login page (an interactive Blazor circuit, which cannot set
/// cookies) to a plain HTTP request that can: the page asks for a ticket after the password
/// (and Phoenix 2FA) passed, then loads /auth/signin?ticket=..., which redeems it once and
/// sets the sign-in cookie. A ticket is random, single-use and expires after 30 seconds.
/// </summary>
public sealed class SignInTickets
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, (AuthenticatedUser User, DateTimeOffset Expires)> _tickets = new();

    public string Issue(AuthenticatedUser user)
    {
        Prune();
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _tickets[ticket] = (user, DateTimeOffset.UtcNow.Add(Lifetime));
        return ticket;
    }

    public AuthenticatedUser? Redeem(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || !_tickets.TryRemove(ticket, out var entry)) return null;
        return entry.Expires > DateTimeOffset.UtcNow ? entry.User : null;
    }

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, entry) in _tickets)
            if (entry.Expires <= now) _tickets.TryRemove(key, out _);
    }
}
