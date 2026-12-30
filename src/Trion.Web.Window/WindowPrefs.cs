using System.Text.Json;
using Microsoft.Win32;

namespace Trion.Web.Window;

/// <summary>
/// The window's own choices (like Trion Desktop's "stay in tray" and "start with Windows"),
/// in %LOCALAPPDATA%\Trion\Window\prefs.json; start with Windows is the HKCU Run entry itself.
/// </summary>
internal sealed class WindowPrefs
{
    private static readonly string File_ =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trion", "Window", "prefs.json");
    private const string RunKey   = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Trion";

    /// <summary>Closing the window keeps Trion in the tray (on by default, as in Trion Desktop).</summary>
    public bool CloseToTray   { get; set; } = true;

    /// <summary>The "still running in the tray" note was shown once.</summary>
    public bool TrayHintShown { get; set; }

    /// <summary>The page's last theme colours (<see cref="TrionStyle.Save"/>), so the next start looks the same at once.</summary>
    public string[]? Theme { get; set; }

    public static WindowPrefs Load()
    {
        try
        {
            return File.Exists(File_) ? JsonSerializer.Deserialize<WindowPrefs>(File.ReadAllText(File_)) ?? new() : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllText(File_, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Opens Trion (in the tray) when this Windows user signs in.</summary>
    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
    }

    /// <param name="exe">Trion.exe in the install folder (not the shadow copy, so updates apply).</param>
    public static void SetStartWithWindows(bool on, string exe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{exe}\" --tray");
        else    key.DeleteValue(RunValue, throwOnMissingValue: false);
    }
}
