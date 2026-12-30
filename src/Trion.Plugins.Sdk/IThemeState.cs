namespace Trion.Plugins.Sdk;

/// <summary>
/// Read access to the active Trion theme, injectable by any plugin component
/// so plugin UI stays visually consistent with the host (chart colors, accents).
/// Backed by a scoped service -- one instance per Blazor circuit.
/// </summary>
public interface IThemeState
{
    /// <summary>Id of the active color scheme (e.g. "TrionBlue").</summary>
    string CurrentColorId { get; }

    /// <summary>True when the dark variant is active.</summary>
    bool IsDark { get; }

    /// <summary>Resolved accent hex for the current color + variant (e.g. "#00D4FF").</summary>
    string PrimaryColor { get; }

    /// <summary>Resolved "info" accent hex for the current variant, for secondary chart series.</summary>
    string InfoColor { get; }

    /// <summary>Fired whenever the color or dark/light variant changes.</summary>
    event Action? OnChanged;
}
