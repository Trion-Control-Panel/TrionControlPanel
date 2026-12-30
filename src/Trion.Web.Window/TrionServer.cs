using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;

namespace Trion.Web.Window;

/// <summary>
/// Finds the local Trion Control Panel and makes sure it is running: normally the "TrionWeb"
/// Windows service, otherwise (portable copy) Trion.Web.exe started as a hidden child.
/// </summary>
internal sealed class TrionServer : IDisposable
{
    public const string ServiceName = "TrionWeb";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        // Only ever talks to this machine; Trion's own certificate is self-signed
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        AllowAutoRedirect = false,
    }) { Timeout = TimeSpan.FromSeconds(3) };

    private Process? _child;

    public TrionServer(string installDir, Uri url)
    {
        InstallDir = installDir;
        Url        = url;
    }

    public string InstallDir { get; }
    public Uri    Url        { get; }

    /// <summary>
    /// Where Trion Control Panel listens: <c>--url</c>, else the first <c>Urls</c> entry of its
    /// appsettings.json, else ASP.NET Core's default. Wildcard hosts become localhost.
    /// </summary>
    public static Uri ResolveUrl(string installDir, string? argUrl)
    {
        var raw = argUrl
               ?? ReadUrls(Path.Combine(installDir, "appsettings.json"))
               ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
               ?? "http://localhost:5000";

        var first = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .OrderBy(u => u.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                       .FirstOrDefault() ?? "http://localhost:5000";
        first = first.Replace("://*", "://localhost").Replace("://+", "://localhost")
                     .Replace("://0.0.0.0", "://localhost").Replace("://[::]", "://localhost");
        return Uri.TryCreate(first, UriKind.Absolute, out var uri) ? uri : new Uri("http://localhost:5000");
    }

    /// <summary>
    /// The installed "TrionWeb" service: the folder of its Trion.Web.exe and the address its command line gives
    /// (<c>--urls</c>, as the installer sets it), from the service's registry entry; null when it is not installed.
    /// </summary>
    public static (string Dir, string? Urls)? FindService()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
            if (key?.GetValue("ImagePath") is not string image || image.Length == 0) return null;
            image = Environment.ExpandEnvironmentVariables(image).Trim();

            // "C:\Program Files\Trion\Trion.Web.exe" --urls http://localhost:57001
            string exe, rest;
            if (image.StartsWith('"'))
            {
                var end = image.IndexOf('"', 1);
                if (end < 0) return null;
                (exe, rest) = (image[1..end], image[(end + 1)..]);
            }
            else
            {
                var space = image.IndexOf(' ');
                (exe, rest) = space < 0 ? (image, "") : (image[..space], image[space..]);
            }
            var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var at    = Array.FindIndex(words, w => w.Equals("--urls", StringComparison.OrdinalIgnoreCase));
            var urls  = at >= 0 && at + 1 < words.Length ? words[at + 1].Trim('"') : null;
            return Path.GetDirectoryName(exe) is { Length: > 0 } dir ? (dir, urls) : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string? ReadUrls(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                CommentHandling     = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            return doc.RootElement.TryGetProperty("Urls", out var urls) && urls.ValueKind == JsonValueKind.String
                ? urls.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<bool> IsUpAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await Http.GetAsync(new Uri(Url, "favicon.ico"), ct);
            return true; // any HTTP answer means Kestrel is listening
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts Trion Control Panel if it is not answering and waits for it. Returns null when it
    /// is up, else what the user should be told.
    /// </summary>
    public async Task<string?> EnsureRunningAsync(IProgress<string> status, CancellationToken ct)
    {
        if (await IsUpAsync(ct)) return null;

        var error = StartServiceOrChild(status);
        if (error is not null) return error;

        status.Report("Waiting for Trion Control Panel to start...");
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (await IsUpAsync(ct)) return null;
            if (_child is { HasExited: true })
                return $"Trion.Web.exe exited (code {_child.ExitCode}). See the Logs folder in {InstallDir}.";
            await Task.Delay(1000, ct);
        }
        return $"Trion Control Panel did not answer at {Url} within 90 seconds.";
    }

    private string? StartServiceOrChild(IProgress<string> status)
    {
        var error = TryStartService(status);
        return error == ServiceMissing ? TryStartChild(status) : error;
    }

    /// <summary>Null when the service is (being) started, <see cref="ServiceMissing"/> when there is none, else an error.</summary>
    private static string? TryStartService(IProgress<string> status)
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
                return null;

            status.Report("Starting the Trion Control Panel service...");
            try
            {
                sc.Start();
            }
            catch (InvalidOperationException)
            {
                // Not allowed as this user: ask Windows for permission once
                var psi = new ProcessStartInfo("sc.exe", $"start {ServiceName}")
                {
                    UseShellExecute = true,
                    Verb            = "runas",
                    WindowStyle     = ProcessWindowStyle.Hidden,
                };
                try
                {
                    Process.Start(psi)?.WaitForExit(15_000);
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return "The Trion Control Panel service is stopped and could not be started (permission was refused).";
                }
            }
            return null;
        }
        catch (InvalidOperationException)
        {
            return ServiceMissing; // service not installed
        }
    }

    private const string ServiceMissing = "\0missing";

    private string? TryStartChild(IProgress<string> status)
    {
        // No service: run the portable copy and stop it again when the window closes
        var exe = Path.Combine(InstallDir, "Trion.Web.exe");
        if (!File.Exists(exe))
            return $"Trion Control Panel is not installed here ({InstallDir}) and no \"{ServiceName}\" service exists.";

        status.Report("Starting Trion Control Panel...");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = InstallDir,
            UseShellExecute  = false,
            CreateNoWindow   = true,
        };
        // The address the window opens, unless the environment names one (the indexer throws for a missing key)
        if (!psi.Environment.TryGetValue("ASPNETCORE_URLS", out var urls) || string.IsNullOrEmpty(urls))
            psi.Environment["ASPNETCORE_URLS"] = Url.GetLeftPart(UriPartial.Authority);
        _child = Process.Start(psi);
        return _child is null ? "Could not start Trion.Web.exe." : null;
    }

    /// <summary>Stops Trion Control Panel if this window started it (never the service).</summary>
    public void Dispose()
    {
        if (_child is null) return;
        try
        {
            if (!_child.HasExited)
            {
                _child.Kill(entireProcessTree: true);
                _child.WaitForExit(10_000);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }
        _child.Dispose();
    }
}
