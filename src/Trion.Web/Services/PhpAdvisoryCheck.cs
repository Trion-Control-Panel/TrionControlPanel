using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Web.Services;

/// <summary>
/// Whether the PHP Trion runs (portable on Windows, the system's on Linux) has a known
/// critical hole (<see cref="PhpAdvisory"/>). Read at most every 10 minutes, since reading
/// the version starts php-cgi or asks the package manager. Shown by Layout/PhpAdvisoryBanner.
/// </summary>
public sealed class PhpAdvisoryCheck(IInfrastructureServices infra, ILogger<PhpAdvisoryCheck> log)
{
    public sealed record Result(string Installed, string SafeVersion, string Source);

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _checkedAt = DateTime.MinValue;
    private Result?  _result;

    /// <summary>Null when PHP is safe, not installed, or its version can't be read.</summary>
    public async Task<Result?> GetAsync()
    {
        if (DateTime.UtcNow - _checkedAt < CacheFor) return _result;
        await _gate.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _checkedAt < CacheFor) return _result;
            _result    = await Task.Run(Check);
            _checkedAt = DateTime.UtcNow;
            return _result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private Result? Check()
    {
        try
        {
            if (infra is not PluginInfrastructureAdapter host || !infra.SupportsManagement) return null;
            // Not GetComponents(): a distribution's patched PHP keeps its old version number,
            // and would show the warning forever
            var installed = host.ComparablePhpVersion();
            var safe      = PhpAdvisory.SafeVersionFor(installed);
            if (installed is null || safe is null) return null;

            var source = infra.GetComponents().FirstOrDefault(c => c.Component == InfraComponent.Php)?.Source ?? "";
            log.LogWarning("PHP {Installed} is affected by {Advisory}; update to {Safe} or newer",
                installed, PhpAdvisory.Name, safe);
            return new Result(installed, safe, source);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Reading the PHP version failed");
            return null;
        }
    }
}
