using Trion.Core.Infrastructure;
using Xunit;

namespace Trion.Core.Tests.Infrastructure;

/// <summary>Which PHP versions Trion warns about (PHP2Shell, fixed 2026-10-21).</summary>
public sealed class PhpAdvisoryTests
{
    [Theory]
    // installed, version to move to (null = safe)
    [InlineData("8.5.1",  "8.5.12")]
    [InlineData("8.5.11", "8.5.12")]
    [InlineData("8.5.12", null)]
    [InlineData("8.5.13", null)]
    [InlineData("8.4.26", "8.4.27")]
    [InlineData("8.4.27", null)]
    [InlineData("8.3.20", "8.3.36")]
    [InlineData("8.3.36", null)]
    [InlineData("8.2.34", "8.2.35")]
    [InlineData("8.1.31", "8.5.12")]  // no fixes for 8.1 any more: newest series
    [InlineData("7.4.33", "8.5.12")]
    [InlineData("8.6.0",  null)]      // released after the fix
    [InlineData("9.0.0",  null)]
    [InlineData("8.3.36-1+ubuntu24.04.1", null)]
    [InlineData("8.3.20-1+ubuntu24.04.1", "8.3.36")]
    [InlineData(null,     null)]
    [InlineData("",       null)]
    [InlineData("8.3",    null)]      // can't tell: no warning
    public void SafeVersionFor(string? installed, string? expected) =>
        Assert.Equal(expected, PhpAdvisory.SafeVersionFor(installed));
}
