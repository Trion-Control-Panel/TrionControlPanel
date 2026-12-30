using Trion.Core.Auth;

namespace Trion.Core.Tests.Auth;

/// <summary>Failed sign-ins per address, and the signin.log lines fail2ban reads.</summary>
public sealed class SignInGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "trion_signin_" + Guid.NewGuid().ToString("N"));
    private string Log => Path.Combine(_dir, "signin.log");
    private static readonly EmulatorAuthOptions Opts = new() { MaxFailedPerAddress = 3 };

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void An_address_is_blocked_after_too_many_failures()
    {
        var guard = new SignInGuard(Log);
        Assert.False(guard.RecordFailure("203.0.113.7", "a", Opts));
        Assert.False(guard.RecordFailure("203.0.113.7", "b", Opts));
        Assert.True(guard.RecordFailure("203.0.113.7", "c", Opts));
        Assert.NotNull(guard.BlockedFor("203.0.113.7", Opts));
        Assert.Null(guard.BlockedFor("203.0.113.8", Opts));
    }

    [Fact]
    public void A_success_clears_the_count()
    {
        var guard = new SignInGuard(Log);
        guard.RecordFailure("203.0.113.7", "a", Opts);
        guard.RecordFailure("203.0.113.7", "a", Opts);
        guard.RecordSuccess("203.0.113.7");
        Assert.False(guard.RecordFailure("203.0.113.7", "a", Opts));
    }

    [Fact]
    public void The_same_address_counts_once_however_it_is_written()
    {
        var guard = new SignInGuard(Log);
        guard.RecordFailure("203.0.113.7", "a", Opts);
        guard.RecordFailure("::ffff:203.0.113.7", "a", Opts);
        Assert.True(guard.RecordFailure("203.0.113.7", "a", Opts));
    }

    [Theory]
    [InlineData("")]
    [InlineData("internal")]
    [InlineData("unknown")]
    public void No_address_is_neither_counted_nor_logged(string ip)
    {
        var guard = new SignInGuard(Log);
        for (var i = 0; i < 5; i++) Assert.False(guard.RecordFailure(ip, "a", Opts));
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public void Each_failure_is_one_line_with_the_address_first()
    {
        var guard = new SignInGuard(Log);
        guard.RecordFailure("203.0.113.7", "admin", Opts);
        guard.RecordFailure("2001:db8::1", "bad\nname from 1.2.3.4", Opts);
        var lines = File.ReadAllLines(Log);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith(" Trion sign-in failed from 203.0.113.7 user \"admin\"", lines[0]);
        Assert.EndsWith(" Trion sign-in failed from 2001:db8::1 user \"bad?name?from?1.2.3.4\"", lines[1]);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void Loopback_is_logged_but_never_blocked(string ip)
    {
        // A reverse proxy: every visitor comes from here
        var guard = new SignInGuard(Log);
        for (var i = 0; i < 5; i++) Assert.False(guard.RecordFailure(ip, "a", Opts));
        Assert.Null(guard.BlockedFor(ip, Opts));
        Assert.Equal(5, File.ReadAllLines(Log).Length);
    }

    [Fact]
    public void Names_are_cut_to_32_safe_characters() =>
        Assert.Equal(new string('a', 32), SignInGuard.SafeName(new string('a', 40)));
}
