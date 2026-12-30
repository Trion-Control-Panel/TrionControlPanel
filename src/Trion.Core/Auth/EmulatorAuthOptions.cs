namespace Trion.Core.Auth;

public sealed class EmulatorAuthOptions
{
    /// <summary>
    /// Number of failed login attempts before the account is locked out.
    /// </summary>
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>
    /// How long the lockout lasts after hitting MaxFailedAttempts.
    /// </summary>
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Failed sign-ins from one address within <see cref="AddressWindow"/> before it is refused (<see cref="SignInGuard"/>).</summary>
    public int MaxFailedPerAddress { get; set; } = 10;

    public TimeSpan AddressWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long an address is refused after <see cref="MaxFailedPerAddress"/>.</summary>
    public TimeSpan AddressLockoutDuration { get; set; } = TimeSpan.FromMinutes(15);
}
