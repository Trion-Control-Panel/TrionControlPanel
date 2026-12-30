using Trion.Core.Abstractions.Settings;

namespace Trion.Web.Services;

public enum UpdateMode
{
    /// <summary>Download and install without asking.</summary>
    Automatic,
    /// <summary>Check and show what is available; install only when the user clicks.</summary>
    NotifyOnly,
    /// <summary>Never check by itself.</summary>
    Manual,
}

/// <summary>How Trion Control Panel and its modules update, set in Settings → Updates.</summary>
public sealed record UpdatePreferences
{
    public UpdateMode TrionMode    { get; init; } = UpdateMode.NotifyOnly;
    public string     TrionChannel { get; init; } = "stable";

    /// <summary>Local hour (0-23) an automatic Trion Control Panel update is installed; -1 = as soon as it is found.</summary>
    public int TrionInstallHour { get; init; } = 4;

    public UpdateMode ModulesMode { get; init; } = UpdateMode.Automatic;

    /// <summary>"beta": modules update to their beta releases while those are newer than stable.</summary>
    public string ModulesChannel { get; init; } = "stable";

    /// <summary>Slugs never updated automatically (still reported as available).</summary>
    public IReadOnlyList<string> ModulesExcluded { get; init; } = [];

    public int CheckIntervalHours { get; init; } = 6;

    public static readonly int[] IntervalChoices = [1, 3, 6, 12, 24];
}

/// <summary>
/// Persists <see cref="UpdatePreferences"/> in the settings database. Defaults come
/// from <c>Modules:AutoUpdate</c> / <c>Modules:AutoUpdateHours</c> for installs that
/// configured those before this page existed.
/// </summary>
public sealed class UpdatePreferencesStore
{
    private const string Key = "updates:preferences";

    private readonly ISettingsRepository _settings;
    private readonly UpdatePreferences   _defaults;
    private UpdatePreferences?           _cached;

    public UpdatePreferencesStore(ISettingsRepository settings, IConfiguration config)
    {
        _settings = settings;
        _defaults = new UpdatePreferences
        {
            ModulesMode        = config.GetValue("Modules:AutoUpdate", true) ? UpdateMode.Automatic : UpdateMode.Manual,
            CheckIntervalHours = Math.Clamp(config.GetValue("Modules:AutoUpdateHours", 6), 1, 24),
        };
    }

    public event Action? Changed;

    public async Task<UpdatePreferences> GetAsync(CancellationToken ct = default)
    {
        if (_cached is not null) return _cached;
        try
        {
            _cached = await _settings.GetAsync<UpdatePreferences>(Key, ct) ?? _defaults;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Settings database not ready (e.g. before setup): run on defaults
            return _defaults;
        }
        return _cached;
    }

    public async Task SaveAsync(UpdatePreferences prefs, CancellationToken ct = default)
    {
        prefs = prefs with
        {
            TrionInstallHour   = Math.Clamp(prefs.TrionInstallHour, -1, 23),
            CheckIntervalHours = Math.Clamp(prefs.CheckIntervalHours, 1, 24),
            TrionChannel       = prefs.TrionChannel is "beta" ? "beta" : "stable",
            ModulesChannel     = prefs.ModulesChannel is "beta" ? "beta" : "stable",
        };
        await _settings.SetAsync(Key, prefs, ct);
        _cached = prefs;
        Changed?.Invoke();
    }
}
