using System.Text.RegularExpressions;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Core.Infrastructure;

/// <summary>
/// Turns <see cref="PhpIniOptions"/> into php.ini lines, for the Windows generator and Trion Agent (Linux) alike.
/// The "other settings" are free names and values, so they are narrowed hard: PHP-FPM reads its ini as root, and
/// a setting that names a file, a folder or an extension (error_log, extension, auto_prepend_file, session.save_path,
/// sendmail_path...) would let a value decide what root opens or loads. Such names are refused, and no value
/// may hold a slash, a backslash or a quote, so no value can be a path at all.
/// </summary>
public static partial class PhpIniConfig
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_]*(\.[a-z0-9_]+){0,3}\z")]
    private static partial Regex NameRule();

    [GeneratedRegex(@"\A[A-Za-z0-9 _.,:&~|^+\-]{0,200}\z")]
    private static partial Regex ValueRule();

    // Parts of a name that mean "a file, a folder, a program or code to load"
    private static readonly string[] Refused =
        ["path", "dir", "file", "log", "extension", "preload", "socket", "sendmail", "prepend", "append", "root",
         "handler", "tmp", "temp", "ini", "cafile", "capath", "command", "browscap", "from", "user_agent", "class",
         "disable_", "open_basedir", "jit"];

    // Settings this class (or the generator around it) writes itself: one place decides each
    private static readonly string[] Own =
        ["memory_limit", "max_execution_time", "upload_max_filesize", "post_max_size", "date.timezone", "display_errors",
         "log_errors", "error_reporting", "file_uploads", "max_file_uploads", "max_input_vars", "max_input_time",
         "default_socket_timeout", "session.gc_maxlifetime", "session.cookie_httponly", "session.cookie_secure",
         "session.cookie_samesite", "expose_php", "allow_url_fopen", "short_open_tag", "opcache.enable",
         "opcache.memory_consumption", "opcache.validate_timestamps", "cgi.fix_pathinfo", "fastcgi.impersonate",
         "allow_url_include"];

    /// <summary>Why a line of "other settings" is not taken, or null.</summary>
    public static string? LineProblem(PhpIniLine line)
    {
        var name = (line.Name ?? "").Trim().ToLowerInvariant();
        if (!NameRule().IsMatch(name) || name.Length > 80) return "A setting's name looks like session.name: small letters, digits, _ and dots.";
        if (Own.Contains(name)) return $"{name} has its own field on this page.";
        if (Refused.Any(name.Contains))
            return $"{name} is not taken here: settings that name a file, a folder, a program or code to load are left to the server's administrator.";
        return ValueRule().IsMatch(line.Value ?? "") ? null
            : "A value can have letters, digits, spaces and . , : _ - + & | ~ ^ only (no slashes or quotes).";
    }

    public static PhpIniOptions Clean(PhpIniOptions? o)
    {
        o ??= new PhpIniOptions();
        return new PhpIniOptions
        {
            DisplayErrors = o.DisplayErrors,
            LogErrors     = o.LogErrors,
            ErrorLevel    = o.ErrorLevel is "all" or "production" or "errors" ? o.ErrorLevel : "default",
            FileUploads         = o.FileUploads,
            PostMaxMb           = Math.Clamp(o.PostMaxMb, 0, 8192),
            MaxFileUploads      = Math.Clamp(o.MaxFileUploads <= 0 ? 20 : o.MaxFileUploads, 1, 1000),
            MaxInputVars        = Math.Clamp(o.MaxInputVars <= 0 ? 1000 : o.MaxInputVars, 100, 1_000_000),
            MaxInputTimeSeconds = Math.Clamp(o.MaxInputTimeSeconds, -1, 86_400),
            SocketTimeoutSeconds = Math.Clamp(o.SocketTimeoutSeconds <= 0 ? 60 : o.SocketTimeoutSeconds, 1, 3600),
            SessionMinutes        = Math.Clamp(o.SessionMinutes <= 0 ? 24 : o.SessionMinutes, 1, 525_600),
            SessionCookieHttpOnly = o.SessionCookieHttpOnly,
            SessionCookieSecure   = o.SessionCookieSecure,
            SessionSameSite       = o.SessionSameSite is "Lax" or "Strict" or "None" ? o.SessionSameSite : "",
            ExposePhp           = o.ExposePhp,
            AllowUrlFopen       = o.AllowUrlFopen,
            ShortOpenTag        = o.ShortOpenTag,
            BlockShellFunctions = o.BlockShellFunctions,
            OpCache           = o.OpCache,
            OpCacheMemoryMb   = Math.Clamp(o.OpCacheMemoryMb <= 0 ? 128 : o.OpCacheMemoryMb, 8, 4096),
            OpCacheCheckFiles = o.OpCacheCheckFiles,
            Other = [.. (o.Other ?? []).Where(l => l is not null && LineProblem(l) is null)
                        .Select(l => new PhpIniLine { Name = l.Name.Trim().ToLowerInvariant(), Value = (l.Value ?? "").Trim() })
                        .DistinctBy(l => l.Name).Take(100)],
        };
    }

    /// <summary>
    /// The lines for everything in <paramref name="options"/>. <paramref name="uploadMb"/> is the largest upload
    /// (<c>upload_max_filesize</c>, written by the caller): a form is never allowed to be smaller than that.
    /// </summary>
    public static IReadOnlyList<string> Lines(PhpIniOptions options, int uploadMb)
    {
        var o = Clean(options);
        static string OnOff(bool on) => on ? "On" : "Off";
        var lines = new List<string>
        {
            "; Errors",
            "error_reporting = " + o.ErrorLevel switch
            {
                "all"        => "E_ALL",
                "production" => "E_ALL & ~E_DEPRECATED & ~E_NOTICE & ~E_USER_DEPRECATED",
                "errors"     => "E_ERROR | E_PARSE | E_CORE_ERROR | E_COMPILE_ERROR | E_USER_ERROR | E_RECOVERABLE_ERROR",
                _            => "E_ALL & ~E_DEPRECATED",
            },
            $"display_errors = {OnOff(o.DisplayErrors)}",
            $"log_errors = {OnOff(o.LogErrors)}",
            "; Requests and uploads",
            $"file_uploads = {OnOff(o.FileUploads)}",
            $"post_max_size = {Math.Max(o.PostMaxMb, uploadMb)}M",
            $"max_file_uploads = {o.MaxFileUploads}",
            $"max_input_vars = {o.MaxInputVars}",
            $"max_input_time = {o.MaxInputTimeSeconds}",
            $"default_socket_timeout = {o.SocketTimeoutSeconds}",
            "; Sessions",
            $"session.gc_maxlifetime = {o.SessionMinutes * 60L}",
            $"session.cookie_httponly = {OnOff(o.SessionCookieHttpOnly)}",
            $"session.cookie_secure = {OnOff(o.SessionCookieSecure)}",
            $"session.cookie_samesite = \"{o.SessionSameSite}\"",
            "; Security",
            $"expose_php = {OnOff(o.ExposePhp)}",
            $"allow_url_fopen = {OnOff(o.AllowUrlFopen)}",
            "allow_url_include = Off",
            $"short_open_tag = {OnOff(o.ShortOpenTag)}",
        };
        if (o.BlockShellFunctions)
            lines.Add("disable_functions = exec,passthru,shell_exec,system,proc_open,popen,pcntl_exec");
        lines.Add("; OPcache");
        lines.Add($"opcache.enable = {(o.OpCache ? 1 : 0)}");
        lines.Add($"opcache.memory_consumption = {o.OpCacheMemoryMb}");
        lines.Add($"opcache.validate_timestamps = {(o.OpCacheCheckFiles ? 1 : 0)}");
        if (o.Other.Count > 0)
        {
            lines.Add("; Other settings");
            // Quoted unless it is a plain number or word: php.ini reads & | ~ ^ in bare values as operators
            lines.AddRange(o.Other.Select(l =>
                Regex.IsMatch(l.Value, @"\A[A-Za-z0-9_.\-]*\z") ? $"{l.Name} = {l.Value}" : $"{l.Name} = \"{l.Value}\""));
        }
        return lines;
    }
}
