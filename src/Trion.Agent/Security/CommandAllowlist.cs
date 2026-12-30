using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Trion.Agent.Security;

public sealed partial class CommandAllowlist
{
    private readonly string[] _allowedInstallRoots;

    public CommandAllowlist(string[] allowedInstallRoots)
    {
        _allowedInstallRoots = allowedInstallRoots
            .Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToArray();
    }

    // Parameterless constructor for DI containers and tests that don't set roots (permissive).
    public CommandAllowlist() : this([]) { }
    // -- Permitted executable file names (case-insensitive on Windows) ---------
    private static readonly HashSet<string> AllowedFileNames = new(
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal)
    {
        // Emulator server binaries
        "worldserver",
        "worldserver.exe",
        "authserver",
        "authserver.exe",
        "mangosd",
        "mangosd.exe",
        "realmd",
        "realmd.exe",
        "bnetserver",       // TrinityCore master's auth server
        "bnetserver.exe",
        "world",            // AscEmu's world and logon servers
        "world.exe",
        "logon",
        "logon.exe",
        // Client data extraction tools (in execution order)
        "mapextractor",
        "mapextractor.exe",
        "ad",
        "ad.exe",
        "vmap4extractor",
        "vmap4extractor.exe",
        "vmap4assembler",
        "vmap4assembler.exe",
        "mmaps_generator",
        "mmaps_generator.exe",
        "MoveMapGen",
        "MoveMapGen.exe",
    };

    // -- Permitted system executables with their own argument rules ------------
    private static readonly Dictionary<string, ArgumentRule> SystemExecutables = new(
        StringComparer.Ordinal)
    {
        ["/usr/bin/systemctl"] = new ArgumentRule(
            AllowedFirstArgs: ["start", "stop", "restart", "status"],
            ServiceNamePattern: ManagedUnitRegex()),
        [@"C:\Windows\System32\sc.exe"] = new ArgumentRule(
            AllowedFirstArgs: ["start", "stop", "query"],
            ServiceNamePattern: ServiceNameRegex()),
    };

    // Package managers, git and msiexec are not here any more: packages go through the typed "package"
    // command and builds through "repack_build", which check every value themselves. A general
    // "run apt-get/git with these arguments" let option flags through (git fetch --upload-pack=...).

    // -- Shell metacharacters that must never appear in any argument -----------
    [GeneratedRegex(@"[;&|`$<>!\\*?{}\[\]()'""]")]
    private static partial Regex ShellMetacharRegex();

    // Same set minus the backslash, for values that are validated as absolute paths.
    // A backslash is the directory separator on Windows, so a path can't be rejected for it.
    [GeneratedRegex(@"[;&|`$<>!*?{}\[\]()'""]")]
    private static partial Regex PathMetacharRegex();

    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    // systemd unit names: dots allowed (php8.3-fpm), but never first, so ".." or "-x" cannot pass
    [GeneratedRegex(@"\A[a-zA-Z0-9_][a-zA-Z0-9_.@\-]{0,63}\z")]
    private static partial Regex ServiceNameRegex();

    // systemctl only touches the services Trion manages (database, web server) and the game servers'
    // own units: never ssh, the agent itself or anything else on the machine.
    [GeneratedRegex(@"\A(mysql|mysqld|mariadb|nginx|php-fpm|php\d\.\d-fpm|php\d{2}-php-fpm|trion-server-[a-z0-9-]{1,80})(\.service)?\z")]
    private static partial Regex ManagedUnitRegex();

    // -- Public validation -----------------------------------------------------

    public bool IsPermitted(string executablePath, string[] arguments)
    {
        if (!IsSafeAbsolutePath(executablePath) || arguments is null)
            return false;

        // No argument may hold a shell metacharacter
        foreach (var arg in arguments)
        {
            if (arg is null || ShellMetacharRegex().IsMatch(arg))
                return false;
        }

        var fileName = Path.GetFileName(executablePath);

        // Emulator executables + extraction tools: check file name, then optionally
        // verify the executable lives under a configured install root.
        if (AllowedFileNames.Contains(fileName))
            return IsUnderAllowedRoot(executablePath);

        // System executables: check full path + argument rules
        if (SystemExecutables.TryGetValue(executablePath, out var rule))
            return ValidateSystemArguments(rule, arguments);

        return false;
    }

    /// <summary>
    /// An absolute local path with no shell metacharacters and no ".." segments.
    /// Backslashes are accepted only on Windows, where they are the separator.
    /// UNC and device paths (\\server\share, \\?\C:\...) are rejected.
    /// </summary>
    private static bool IsSafeAbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (!Path.IsPathRooted(path))
            return false;

        if (IsWindows)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return false;
            if (PathMetacharRegex().IsMatch(path))
                return false;
        }
        else if (ShellMetacharRegex().IsMatch(path))
        {
            return false;
        }

        // The path must name its target directly
        return !path.Split('/', '\\').Contains("..");
    }

    // Exactly a verb and a name: no flags (they were skipped unchecked before), nothing after the name
    private static bool ValidateSystemArguments(ArgumentRule rule, string[] arguments) =>
        arguments.Length == 2
        && rule.AllowedFirstArgs.Contains(arguments[0], StringComparer.Ordinal)
        && !arguments[1].StartsWith('-')
        && rule.ServiceNamePattern.IsMatch(arguments[1]);

    /// <summary>
    /// When <see cref="AgentOptions.AllowedInstallRoots"/> is configured, verifies the
    /// executable path starts with one of the allowed roots.
    /// Returns true unconditionally when no roots are configured (development / permissive mode).
    /// </summary>
    /// <summary>An emulator server or extraction tool (by file name), not a system program.</summary>
    public static bool IsGameExecutable(string executablePath) =>
        AllowedFileNames.Contains(Path.GetFileName(executablePath));

    private bool IsUnderAllowedRoot(string executablePath)
    {
        if (_allowedInstallRoots.Length == 0)
            return true;

        var fullExe = Path.GetFullPath(executablePath);
        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var root in _allowedInstallRoots)
        {
            if (fullExe.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
                fullExe.StartsWith(root + Path.AltDirectorySeparatorChar, comparison))
                return true;
        }

        return false;
    }

    private sealed record ArgumentRule(
        string[] AllowedFirstArgs,
        Regex ServiceNamePattern);
}
