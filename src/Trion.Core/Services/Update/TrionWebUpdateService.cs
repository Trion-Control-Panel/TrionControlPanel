using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Plugins.Sdk.Monitoring;

namespace Trion.Core.Services.Update;

/// <summary>
/// Checks Phoenix's repack-style release catalog for a newer Trion Control Panel build,
/// downloads it to a staging directory, then hands off to the platform-specific
/// Trion.Web.Updater helper process to actually stop the service, replace the
/// install directory, and start it again -- Trion.Web itself never touches its
/// own running binaries (can't on Linux under systemd's ProtectSystem=strict,
/// and shouldn't on Windows either, since the running exe's files are locked).
/// </summary>
public sealed class TrionWebUpdateService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly ILogger    _log;
    private readonly PhoenixIdentityService _identity;

    public TrionWebUpdateService(PhoenixIdentityService identity, TrionLogger trionLogger)
    {
        _identity = identity;
        _log      = trionLogger.CreateLogger(nameof(TrionWebUpdateService));
    }

    // Trion.Web's version (stamped from VERSION), the one the updater compares against too.
    // Not this assembly's: Trion.Core is never stamped and always says 1.0.0.0, which made
    // every 0.x release look older than the running build.
    public static string CurrentVersion =>
        (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(TrionWebUpdateService).Assembly)
            .GetName().Version?.ToString(4) ?? "0.0.0.0";

    /// <summary>
    /// The release this install takes. Trion updates only the way it was installed, the same on both systems:
    /// "windows-setup" (the next TrionSetup, run silently) and "linux-setup" (the next install package, whose
    /// install.sh the self-updater runs as root, so Trion Agent and the units are updated too). Portable copies and
    /// the bare archives are never used (the owner's rule, 2026-12-12).
    /// </summary>
    public static string CurrentOs => OperatingSystem.IsWindows() ? "windows-setup" : "linux-setup";

    /// <summary>The folder install.sh puts Trion.Web in (deploy/linux/install.sh).</summary>
    private const string LinuxInstallDir = "/opt/trion/web";

    /// <summary>
    /// This copy was installed by the setup of its system and can update itself: on Windows TrionSetup's uninstall
    /// entry points at this folder, on Linux it runs from /opt/trion/web as install.sh set it up.
    /// </summary>
    public static bool CanUpdateItself => OperatingSystem.IsWindows()
        ? InstalledBySetup
        : string.Equals(AppContext.BaseDirectory.TrimEnd('/'), LinuxInstallDir, StringComparison.Ordinal);

    /// <summary>Why this copy cannot update itself (null when it can).</summary>
    public static string? CannotUpdateReason => CanUpdateItself ? null : OperatingSystem.IsWindows()
        ? "This copy was not installed with TrionSetup. Install Trion with TrionSetup to get updates."
        : "This copy was not installed with install.sh. Install Trion with the Linux install package to get updates.";

    /// <summary>The installer's AppId (installer\TrionSetup.iss).</summary>
    private const string SetupAppId = "{7E1C4B2A-5D93-4F6E-A8B0-3C2D9E4F1A6B}";

    /// <summary>TrionSetup installed this copy: its uninstall entry points at this folder.</summary>
    public static bool InstalledBySetup { get; } = FindSetupInstall();

    private static bool FindSetupInstall()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{SetupAppId}_is1");
            return key?.GetValue("InstallLocation") is string dir && dir.Length > 0
                && string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public async Task<(bool UpdateAvailable, TrionWebRelease? Release, string? Error)> CheckForUpdateAsync(
        string channel = "stable", CancellationToken ct = default)
    {
        if (CannotUpdateReason is { } reason)
            return (false, null, reason);
        try
        {
            var release = await FindReleaseAsync(channel, CurrentOs, ct);
            if (release is null)
                return (false, null, null); // no active release published for this (channel, os) yet

            var isNewer = CompareVersions(release.Version, CurrentVersion) > 0;
            return (isNewer, release, null);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Update check failed.");
            return (false, null, ex.Message);
        }
    }

    /// <summary>
    /// The release's link as Phoenix hands it out now, or the one it came with when Phoenix cannot be asked or
    /// offers another version by now (the signature check still decides). Channel beta finds stable releases too.
    /// </summary>
    private async Task<string> FreshDownloadUrlAsync(TrionWebRelease release, CancellationToken ct)
    {
        try
        {
            var now = await FindReleaseAsync("beta", release.Os, ct);
            if (now?.Version == release.Version && !string.IsNullOrEmpty(now.DownloadUrl)) return now.DownloadUrl;
            if (release.Channel != "beta")
            {
                now = await FindReleaseAsync("stable", release.Os, ct);
                if (now?.Version == release.Version && !string.IsNullOrEmpty(now.DownloadUrl)) return now.DownloadUrl;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _log.LogDebug(ex, "Could not refresh the download link; using the one from the check.");
        }
        return release.DownloadUrl;
    }

    private async Task<TrionWebRelease?> FindReleaseAsync(string channel, string os, CancellationToken ct)
    {
        var url = ApiEndpoints.WebUpdateUrl(PhoenixBackend.Host, channel, os);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        await _identity.AddKeyAsync(req, ct);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var release = await resp.Content.ReadFromJsonAsync<TrionWebRelease>(cancellationToken: ct);
        // Older Phoenix versions answer "no active release" with 200 + {"error": ...}.
        return release is null || string.IsNullOrEmpty(release.Version) ? null : release;
    }

    /// <summary>
    /// Downloads the release archive to a fresh staging directory. Does not touch
    /// the install dir. On Linux this deliberately does NOT use the OS temp dir --
    /// trion-web.service runs with PrivateTmp=yes, so its /tmp is a private mount
    /// invisible to the separate trion-web-updater@.service that later needs to
    /// read the staged file; /run/trion is shared (already an explicit
    /// ReadWritePaths entry for the Agent socket) so it's used instead.
    /// </summary>
    public async Task<(bool Success, string? StagedPath, string? Error)> DownloadAsync(
        TrionWebRelease release, Action<UpdateProgress>? onProgress, CancellationToken ct = default)
    {
        // Linux: in Trion's data folder (/var/lib/trion as a service), which Trion.Web can write
        // and the polkit rule for the updater expects (deploy/linux/trion-web-updater.rules)
        var stagingRoot = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "trion-web-update")
            : Setup.TrionPaths.Data("update-staging");
        var stagingDir  = Path.Combine(stagingRoot, release.Version);
        Directory.CreateDirectory(stagingDir);

        // Version ends up in file paths here and in the updater: digits and dots only.
        if (!System.Text.RegularExpressions.Regex.IsMatch(release.Version, @"^\d{1,9}(\.\d{1,9}){3}$"))
            return (false, null, $"Invalid release version '{release.Version}'.");
        if (release.Os != CurrentOs)
            return (false, null, $"Release is for {release.Os}, this install is {CurrentOs}.");
        if (CannotUpdateReason is { } reason)
            return (false, null, reason);

        // The names the installers and Trion.Web.Updater expect
        var destPath = Path.Combine(stagingDir, release.Os == "windows-setup"
            ? $"TrionSetup-{release.Version}.zip"
            : $"TrionSetup-{release.Version}-linux.tar.gz");

        // Phoenix's link lasts hours, and the release may have been found long before (an automatic update
        // waits for its install hour, the update card for a click): ask for a fresh one for the same version
        var downloadUrl = await FreshDownloadUrlAsync(release, ct);

        try
        {
            using var resp = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var total = resp.Content.Headers.ContentLength ?? release.FileSize;
            await using var httpStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(
                destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int  read;
            while ((read = await httpStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                totalRead += read;

                var percent = total > 0 ? (int)(totalRead * 100 / total) : 0;
                onProgress?.Invoke(new UpdateProgress(
                    "Downloading", Math.Min(percent, 99),
                    $"{MetricsFormatter.FormatBytes(totalRead)}" +
                    (total > 0 ? $" / {MetricsFormatter.FormatBytes(total)}" : "")));
            }

            // Release os/version come from Phoenix, but they are part of the signed payload,
            // so a tampered value fails verification just like a tampered archive.
            await fileStream.DisposeAsync();
            if (!ReleaseSignature.Verify(destPath, release.Version, release.Os, release.Signature))
            {
                File.Delete(destPath);
                var msg = string.IsNullOrWhiteSpace(release.Signature)
                    ? "This release is not signed. Refusing to install it."
                    : "Release signature verification failed. The download may have been tampered with.";
                _log.LogWarning("Rejected update {Version}: {Reason}", release.Version, msg);
                onProgress?.Invoke(new UpdateProgress("Failed", -1, msg, IsError: true));
                return (false, null, msg);
            }

            // The privileged updater re-checks this signature itself before installing.
            await File.WriteAllTextAsync(destPath + ".sig", release.Signature, ct);

            onProgress?.Invoke(new UpdateProgress("Staged", 100, $"Downloaded and verified: {destPath}"));
            return (true, destPath, null);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Update download failed for {Version}.", release.Version);
            onProgress?.Invoke(new UpdateProgress("Failed", -1, ex.Message, IsError: true));
            return (false, null, ex.Message);
        }
    }

    /// <summary>
    /// Triggers the platform-specific privileged updater for the staged archive,
    /// then stops this application so the updater can safely stop the service,
    /// replace files, and start it again.
    ///
    /// Windows: the next TrionSetup, run silently by the service (LocalSystem: no UAC prompt).
    ///
    /// Linux: trion-web.service is intentionally unprivileged (runs as user "trion",
    /// ProtectSystem=strict makes /opt/trion read-only to it and everything it
    /// spawns). It cannot elevate itself, so instead of launching the updater
    /// directly this starts a separate, unprivileged-user-triggerable systemd
    /// template unit (trion-web-updater@.service, root, no sandboxing) via
    /// `systemctl start --no-block trion-web-updater@<escaped-path>.service`, which a polkit
    /// rule allows for user trion (deploy/linux/trion-web-updater.rules). Not sudo: the unit's
    /// NoNewPrivileges=yes blocks it. --no-block, because the updater stops this service. The updater checks the
    /// install package's signature and runs its install.sh, which replaces Trion.Web, Trion Agent and the units.
    /// </summary>
    public async Task LaunchUpdaterAndShutdownAsync(string stagedArchivePath, IHostApplicationLifetime lifetime)
    {

        if (OperatingSystem.IsWindows() && Path.GetFileName(stagedArchivePath).StartsWith("TrionSetup-", StringComparison.OrdinalIgnoreCase))
        {
            // Installed by TrionSetup: the next installer, verified with the archive, runs silently. It stops this
            // service, replaces the files and starts it again; as LocalSystem there is no UAC prompt, and the
            // window (it runs from its own copy) just reconnects.
            var setupDir = Path.Combine(Path.GetDirectoryName(stagedArchivePath)!, "setup");
            if (Directory.Exists(setupDir)) Directory.Delete(setupDir, true);
            System.IO.Compression.ZipFile.ExtractToDirectory(stagedArchivePath, setupDir);
            var setupExe = Directory.EnumerateFiles(setupDir, "TrionSetup*.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("The installer release holds no TrionSetup .exe.", stagedArchivePath);

            var psi = new ProcessStartInfo { FileName = setupExe, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = setupDir };
            foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/update=1", $"/LOG={Path.Combine(setupDir, "setup.log")}" })
                psi.ArgumentList.Add(arg);
            _log.LogWarning("Running the installer {Exe} and shutting down for the update.", setupExe);
            Process.Start(psi);
        }
        else if (OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Only the TrionSetup installer updates Trion on Windows.");
        }
        else
        {
            var escapedPath = (await RunAndCaptureAsync("systemd-escape", "--path", stagedArchivePath)).Trim();
            if (string.IsNullOrEmpty(escapedPath))
                throw new InvalidOperationException("systemd-escape did not return a path (is systemd installed?).");

            var unit = $"trion-web-updater@{escapedPath}.service";
            _log.LogWarning("Starting {Unit} and shutting down for self-update.", unit);

            var start = await RunAndCaptureAsync("systemctl", "start", "--no-block", unit);
            _log.LogInformation("systemctl start output: {Output}", start);
        }

        // Give the detached updater/systemd unit a moment to fully spawn before we go down.
        _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => lifetime.StopApplication());
    }

    private static async Task<string> RunAndCaptureAsync(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = fileName,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");

        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"'{fileName}' exited {proc.ExitCode}: {stderr}");

        return stdout;
    }

    private static int CompareVersions(string a, string b)
    {
        var va = Version.TryParse(a, out var pa) ? pa : new Version(0, 0, 0, 0);
        var vb = Version.TryParse(b, out var pb) ? pb : new Version(0, 0, 0, 0);
        return va.CompareTo(vb);
    }
}
