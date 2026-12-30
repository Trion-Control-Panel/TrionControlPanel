using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Trion.Core.Database;
using Trion.Core.Constants;
using Trion.Core.Infrastructure;
using Trion.Core.Logging;

namespace Trion.Core.Database;

/// <summary>
/// Handles detection, portable installation, lifecycle management, and hardware-tuned
/// configuration of MySQL 8.  All paths are relative to the application's base directory
/// so the whole folder is portable.
/// </summary>
public sealed class MySqlSetupService : IMySqlSetupService, IDisposable
{
    // -- MySQL version + port ---------------------------------------------------

    private static readonly string MySqlVersion = ExternalLinks.MySqlVersion;
    private const int MySqlPort = 3306;

    // -- Paths (all under AppDir so the installation is portable) --------------

    private static readonly string AppDir    = AppDomain.CurrentDomain.BaseDirectory;
    private static readonly string DbDir     = Path.Combine(AppDir, "database");
    private static readonly string MyIniPath = Path.Combine(AppDir, "my.ini");
    private static readonly string LogDir    = Path.Combine(AppDir, "logs", "database");
    private static readonly string MysqldExe = Path.Combine(DbDir, "bin", "mysqld.exe");
    private static readonly string MysqlExe  = Path.Combine(DbDir, "bin", "mysql.exe");
    private static readonly string DataDir   = Path.Combine(DbDir, "data");

    // -- HTTP client ------------------------------------------------------------

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    static MySqlSetupService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) TrionControlPanel/1.0");
    }

    // -- Win32 P/Invoke -- graceful Ctrl+C shutdown (same as old Desktop app) ---

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate? handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);
    private const uint CtrlCEvent = 0;

    // -- Dependencies ----------------------------------------------------------

    private readonly IInfraSettings                    _settings;
    private readonly IInfraHost                _host;
    private readonly ILogger<MySqlSetupService>          _logger;
    
    // -- Setup operation state -------------------------------------------------

    public event Action<string>?            ProgressChanged;
    public event Action<DownloadProgress?>? DownloadProgressChanged;

    public bool              IsRunning       { get; private set; }
    public string            LastMessage     { get; private set; } = string.Empty;
    public DownloadProgress? CurrentDownload { get; private set; }

    // -- Process lifecycle state ------------------------------------------------

    private volatile int               _processId;
    private          DateTime          _processStartTime;
    private          CancellationTokenSource? _monitorCts;
    private readonly SemaphoreSlim     _startStopLock = new(1, 1);

    private          int               _crashCount;
    private const    int               MaxCrashRestarts = 5;

    public event Action<bool>? StatusChanged;

    public bool IsProcessRunning
    {
        get
        {
            var pid = _processId;
            if (pid <= 0) return false;
            try   { return !Process.GetProcessById(pid).HasExited; }
            catch (ArgumentException) { return false; }
        }
    }

    public int?      ProcessId => _processId > 0 ? _processId         : null;
    public DateTime? StartTime => _processId > 0 ? _processStartTime  : null;
    public TimeSpan  Uptime    => _processId > 0
        ? DateTime.Now - _processStartTime
        : TimeSpan.Zero;

    // -- Constructor -----------------------------------------------------------

    public MySqlSetupService(IInfraSettings settings, IInfraHost host, ILogger<MySqlSetupService> logger)
    {
        _settings      = settings;
        _host          = host;
        _logger        = logger;

        // Trion's settings live in this MySQL: Program.cs started it before anything else
        // (SettingsStorage), so take that process over instead of starting a second one
        if (Setup.SettingsStorage.StartedPortablePid is { } pid)
        {
            try
            {
                var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    _processId        = pid;
                    _processStartTime = proc.StartTime;
                    BeginMonitoring();
                }
            }
            catch (ArgumentException) { /* it exited meanwhile */ }
        }
        // Trion's own mysqld already runs (the Trion before an update left it running, as it does the game
        // servers): take it over at once, without asking, instead of showing it stopped. Another MySQL is asked about
        else if (OperatingSystem.IsWindows() && FindUntracked() is { IsTrionsOwn: true } own)
        {
            Track(own.ProcessId);
            _logger.LogInformation("Took over Trion's MySQL that was already running (PID {Pid}).", own.ProcessId);
        }
    }

    // -- A mysqld Trion does not track -----------------------------------------

    private static readonly string[] ServerNames = ["mysqld", "mariadbd"];

    private Trion.Plugins.Sdk.Infrastructure.UnmanagedProcess? _untracked;
    private DateTime _untrackedAt;

    /// <inheritdoc/>
    public Trion.Plugins.Sdk.Infrastructure.UnmanagedProcess? FindUntracked()
    {
        if (!OperatingSystem.IsWindows() || _isUsingSystemMySQL || IsProcessRunning) return null;
        // Status is read every few seconds: look again at most every 5 s
        if (DateTime.UtcNow - _untrackedAt < TimeSpan.FromSeconds(5)) return _untracked;

        Trion.Plugins.Sdk.Infrastructure.UnmanagedProcess? found = null;
        foreach (var name in ServerNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    string? path = null; DateTime? started = null;
                    try { path = p.MainModule?.FileName; } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                    try { started = p.StartTime; } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                    var own = path is not null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(MysqldExe), StringComparison.OrdinalIgnoreCase);
                    var candidate = new Trion.Plugins.Sdk.Infrastructure.UnmanagedProcess(p.Id, name, path, own, started);
                    // Trion's own first: that is the one Start would collide with on its data folder
                    if (found is null || own && !found.IsTrionsOwn) found = candidate;
                }
            }
        }
        _untracked   = found;
        _untrackedAt = DateTime.UtcNow;
        return found;
    }

    /// <inheritdoc/>
    public async Task AdoptAsync(int processId, CancellationToken ct = default)
    {
        await _startStopLock.WaitAsync(ct);
        try
        {
            if (IsProcessRunning) throw new InvalidOperationException("Trion's MySQL is already running.");
            var p = ServerProcess(processId);
            Track(p.Id);
            Report($"Took over MySQL (PID {p.Id}).");
            Notify($"MySQL server taken over (PID {p.Id}).");
            StatusChanged?.Invoke(true);
        }
        finally { _startStopLock.Release(); }
    }

    /// <inheritdoc/>
    public async Task ReplaceAsync(int processId, CancellationToken ct = default)
    {
        await _startStopLock.WaitAsync(ct);
        try
        {
            if (IsProcessRunning) throw new InvalidOperationException("Trion's MySQL is already running.");
            var p = ServerProcess(processId);
            Report($"Stopping the MySQL that was running (PID {p.Id})...");
            try { await SendCtrlC(p); } catch { /* not a console process of ours: killed below */ }
            if (!p.WaitForExit(15_000))
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            _untrackedAt = default;
        }
        finally { _startStopLock.Release(); }
        await StartAsync(ct: ct);
    }

    // A mysqld/mariadbd by id, never any other program
    private static Process ServerProcess(int processId)
    {
        Process p;
        try { p = Process.GetProcessById(processId); }
        catch (ArgumentException) { throw new InvalidOperationException($"Process {processId} is not running any more."); }
        if (p.HasExited || !ServerNames.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Process {processId} is not a MySQL server.");
        return p;
    }

    private void Track(int pid)
    {
        _processId = pid;
        try   { _processStartTime = Process.GetProcessById(pid).StartTime; }
        catch { _processStartTime = DateTime.Now; }
        _crashCount  = 0;
        _untracked   = null;
        _untrackedAt = default;
        BeginMonitoring();
    }

    // -- Installation flags ----------------------------------------------------

    /// <summary>True when the binary was extracted (mysqld.exe exists).</summary>
    private bool IsBinaryExtracted => File.Exists(MysqldExe);

    /// <summary>True when the data directory was initialised.</summary>
    private bool IsDataInitialized => Directory.Exists(DataDir);

    /// <summary>Fully installed = binary extracted + data directory initialised.</summary>
    public bool IsInstalled => IsBinaryExtracted && IsDataInitialized;

    private bool _isUsingSystemMySQL;

    /// <inheritdoc/>
    public bool IsUsingSystemMySQL => _isUsingSystemMySQL;

    // -- Startup check ---------------------------------------------------------

    public async Task RunStartupCheckAsync(CancellationToken ct = default)
    {
        IsRunning = true;
        try
        {
            // Already in system-MySQL mode from a previous run — nothing to do.
            if (_isUsingSystemMySQL)
            {
                Report("Using system MySQL — skipping setup.");
                return;
            }

            // Portable MySQL is absent but port 3306 is occupied — assume a system server.
            if (!IsInstalled && IsPort3306InUse())
            {
                _isUsingSystemMySQL = true;
                await ConfigureForSystemMySqlAsync(ct);
                return;
            }

            if (IsInstalled)
            {
                Report("MySQL detected. Refreshing hardware-tuned configuration...");
                GenerateMyIni();
                Notify("MySQL configuration updated for current hardware.");
                Report("MySQL configuration updated. Starting MySQL...");
                await StartAsync(ct: ct);
                return;
            }

            // -- Download + extract (skip if binary already extracted from a previous
            //    attempt that crashed before initialization completed) --------------
            if (IsBinaryExtracted)
            {
                Report("MySQL binaries found – resuming initialization from previous attempt...");
            }
            else
            {
                Notify($"MySQL not found – starting download of portable MySQL {MySqlVersion}...");
                Report($"MySQL not found – downloading portable MySQL {MySqlVersion}...");
                var zipPath = await DownloadMySqlAsync(ct);
                Notify("MySQL download complete. Extracting files...");

                Report("Extracting MySQL files...");
                ExtractMySql(zipPath);
                File.Delete(zipPath);
            }

            Report("Generating hardware-tuned my.ini...");
            Directory.CreateDirectory(LogDir);
            GenerateMyIni();

            Report("Initializing MySQL data directory...");
            await InitializeDataDirectoryAsync(ct);

            // Diagnostic snapshot before starting the daemon
            _logger.LogDebug("my.ini path : {Path}  (exists={Exists})", MyIniPath, File.Exists(MyIniPath));
            _logger.LogDebug("mysqld.exe  : {Path}  (exists={Exists})", MysqldExe, File.Exists(MysqldExe));
            _logger.LogDebug("data dir    : {Path}  (exists={Exists})", DataDir, Directory.Exists(DataDir));
            int dataFileCount = Directory.Exists(DataDir)
                ? Directory.GetFiles(DataDir, "*", SearchOption.AllDirectories).Length : 0;
            _logger.LogDebug("data dir files: {Count}", dataFileCount);

            Report("Starting MySQL for first-time user setup...");
            using var mysqld = StartMysqldProcess(out var stderrCapture);

            Report("Waiting for MySQL to accept connections...");
            await WaitForMysqlAsync(mysqld, stderrCapture, ct);

            Report("Creating databases and 'phoenix' user...");
            await CreatePhoenixUserAsync(ct);

            // Graceful shutdown of the init instance
            await Task.Delay(500, ct);
            try { mysqld.Kill(entireProcessTree: true); } catch { /* already exited */ }
            try { await mysqld.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct); } catch { }

            _settings.DBInstalled  = true;
            _settings.DBLocation   = DbDir;
            _settings.DBWorkingDir = Path.Combine(DbDir, "bin");
            _settings.DBExeLoc     = MysqldExe;
            _settings.DBExeName    = "mysqld";
            _settings.Save();

            Notify("MySQL installed and configured successfully.");
            Report("MySQL installed. Starting MySQL...");
            await StartAsync(ct: ct);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("MySQL setup was cancelled by user or application shutdown.");
            Notify("MySQL setup was cancelled.");
            Report("MySQL setup was cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogException(ex, nameof(RunStartupCheckAsync));
            Notify($"MySQL setup failed: {ex.Message}");
            Report($"MySQL setup failed: {ex.Message}");
            throw;
        }
        finally
        {
            IsRunning = false;
            ProgressChanged?.Invoke(LastMessage);
        }
    }

    // -- Process lifecycle -----------------------------------------------------

    public async Task StartAsync(bool? hideConsole = null, CancellationToken ct = default)
    {
        if (_isUsingSystemMySQL)
        {
            Report("Using system MySQL — Trion does not manage its lifecycle.");
            return;
        }

        if (!IsInstalled)
        {
            Report("MySQL is not installed. Run startup check first.");
            return;
        }

        // null = read from settings (default behaviour)
        bool hide = hideConsole ?? _settings.ConsoleHide;

        await _startStopLock.WaitAsync(ct);
        try
        {
            if (IsProcessRunning)
            {
                Report("MySQL is already running.");
                return;
            }

            // A second mysqld next to a running one ends at once (port and data folder taken). Trion's own left
            // running (an update) is simply taken over; anything else must be chosen in the page (adopt or replace)
            _untrackedAt = default;
            if (FindUntracked() is { } running)
            {
                if (running.IsTrionsOwn)
                {
                    Track(running.ProcessId);
                    Report($"Took over Trion's MySQL that was already running (PID {running.ProcessId}).");
                    StatusChanged?.Invoke(true);
                    return;
                }
                throw new InvalidOperationException(
                    $"Another MySQL server is already running ({running.Name}, PID {running.ProcessId}" +
                    (running.Path is null ? "" : $", {running.Path}") + "). Adopt it, or stop it and start Trion's.");
            }

            GenerateMyIni();

            // --no-monitor: disables MySQL 8's built-in monitor/child-process pattern.
            //   Without it, mysqld spawns a second mysqld as the real server while
            //   the first acts as a watchdog -- giving two PIDs, only one of which
            //   does any actual work.  Since we handle crash detection ourselves via
            //   MonitorLoopAsync, the built-in monitor is redundant.
            //
            // --console: only passed when a visible window is requested; the WPF app
            //   has no console handle, so passing it while hidden causes an immediate exit.
            string args = hide
                ? $"--defaults-file=\"{MyIniPath}\" --no-monitor"
                : $"--defaults-file=\"{MyIniPath}\" --no-monitor --console";

            var psi = new ProcessStartInfo
            {
                FileName        = MysqldExe,
                Arguments       = args,
                UseShellExecute = false,
                CreateNoWindow  = hide,
            };

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start mysqld.");

            _processId        = proc.Id;
            _processStartTime = DateTime.Now;

            Report($"MySQL started (PID: {proc.Id}).");
            Notify($"MySQL server started (PID: {proc.Id}).");
            StatusChanged?.Invoke(true);

            BeginMonitoring();
        }
        finally
        {
            _startStopLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_isUsingSystemMySQL)
        {
            Report("Using system MySQL — Trion does not manage its lifecycle.");
            return;
        }

        await _startStopLock.WaitAsync(ct);
        try
        {
            var pid = _processId;
            if (pid <= 0)
            {
                Report("MySQL is not running.");
                return;
            }

            Report("Stopping MySQL (sending Ctrl+C)...");

            try
            {
                var proc = Process.GetProcessById(pid);
                await SendCtrlC(proc);

                if (!proc.WaitForExit(15_000))
                {
                    Report("MySQL did not respond to Ctrl+C – force killing...");
                    proc.Kill(entireProcessTree: true);
                    try { await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct); }
                    catch { /* timeout on kill is acceptable */ }
                }
            }
            catch (ArgumentException) { /* process already exited -- that's fine */ }

            ClearProcessState();
            _crashCount = 0;

            Report("MySQL stopped.");
            Notify("MySQL server stopped.");
            StatusChanged?.Invoke(false);
        }
        finally
        {
            _startStopLock.Release();
        }
    }

    // -- Monitor loop -- detects unexpected mysqld exit -------------------------

    private void BeginMonitoring()
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;
        _ = Task.Run(() => MonitorLoopAsync(token), token);
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(3_000, ct); }
            catch (OperationCanceledException) { return; }

            var pid = _processId;
            if (pid <= 0) return;

            bool alive;
            try   { alive = !Process.GetProcessById(pid).HasExited; }
            catch (ArgumentException) { alive = false; }

            if (!alive)
            {
                ClearProcessState();
                _logger.LogWarning("mysqld (PID {Pid}) exited unexpectedly – possible crash.", pid);
                StatusChanged?.Invoke(false);

                if (_settings.ServerCrashDetection)
                {
                    if (_crashCount >= MaxCrashRestarts)
                    {
                        _crashCount = 0;
                        string giveUp = $"MySQL crashed {MaxCrashRestarts} times – auto-restart disabled.";
                        _logger.LogWarning("{Message}", giveUp);
                        Report("MySQL stopped unexpectedly.");
                        Notify(giveUp);
                        return;
                    }

                    _crashCount++;
                    string msg = $"MySQL crashed – restart attempt {_crashCount}/{MaxCrashRestarts}...";
                    _logger.LogInformation("{Message}", msg);
                    Report(msg);
                    Notify($"MySQL stopped unexpectedly. Restarting ({_crashCount}/{MaxCrashRestarts})...");

                    // Brief pause before restart -- gives the OS time to release ports
                    await Task.Delay(2_000, CancellationToken.None);

                    try   { await StartAsync(); }
                    catch (Exception ex) { _logger.LogException(ex, "MySqlSetupService crash restart"); }
                }
                else
                {
                    Report("MySQL process exited unexpectedly.");
                    Notify("MySQL server stopped unexpectedly.");
                }

                return;
            }
        }
    }

    private void ClearProcessState()
    {
        _processId        = 0;
        _processStartTime = default;
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = null;
    }

    // -- Graceful Ctrl+C (identical logic to old Desktop AppExecuteManager) ----

    private static async Task SendCtrlC(Process process)
    {
        // 1. Attach our process to the target's console group
        AttachConsole((uint)process.Id);

        // 2. Suppress Ctrl+C in our own process so we don't terminate ourselves
        SetConsoleCtrlHandler(null, add: true);

        // 3. Broadcast Ctrl+C to every process sharing this console
        GenerateConsoleCtrlEvent(CtrlCEvent, 0);

        // 4. Give the signal time to propagate
        await Task.Delay(1_000);

        // 5. Detach and restore our Ctrl+C handler
        FreeConsole();
        SetConsoleCtrlHandler(null, add: false);
    }

    // -- Repair / Uninstall / Reinstall ----------------------------------------

    public async Task RepairAsync(CancellationToken ct = default)
    {
        if (!IsInstalled)
        {
            Report("MySQL is not installed – nothing to repair.");
            return;
        }

        Report("Stopping MySQL for repair...");
        await StopAsync(ct);

        Report("Regenerating hardware-tuned my.ini...");
        GenerateMyIni();
        Notify("MySQL configuration repaired.");

        Report("Restarting MySQL...");
        await StartAsync(ct: ct);
    }

    public async Task UninstallAsync(CancellationToken ct = default)
    {
        if (IsProcessRunning)
        {
            Report("Stopping MySQL before uninstall...");
            await StopAsync(ct);
        }

        Report("Removing MySQL files...");
        if (Directory.Exists(DbDir))
            await Task.Run(() => Directory.Delete(DbDir, recursive: true), ct);

        if (File.Exists(MyIniPath))
            File.Delete(MyIniPath);

        _settings.DBInstalled  = false;
        _settings.DBLocation   = string.Empty;
        _settings.DBWorkingDir = string.Empty;
        _settings.DBExeLoc     = string.Empty;
        _settings.Save();

        Report("MySQL uninstalled.");
        Notify("MySQL has been uninstalled.");
    }

    public async Task ReinstallAsync(CancellationToken ct = default)
    {
        Report("Preparing for reinstall – uninstalling current installation...");
        await UninstallAsync(ct);

        Report("Starting fresh MySQL installation...");
        await RunStartupCheckAsync(ct);
    }

    // -- Dispose ---------------------------------------------------------------

    public void Dispose()
    {
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _startStopLock.Dispose();
    }

    // -- Progress helpers ------------------------------------------------------

    private void Report(string message)
    {
        LastMessage = message;
        ProgressChanged?.Invoke(message);
        _logger.LogInformation("{Message}", message);
    }

    private void Notify(string message) => _host.Notify($"[MySQL] {message}");

    // -- my.ini generation -----------------------------------------------------

    public void GenerateMyIni()
    {
        // -- Hardware probing --------------------------------------------------
        long totalRamMb = GetTotalPhysicalRamMb();
        int  cpuCores   = Environment.ProcessorCount;

        // -- InnoDB buffer pool: 40 % of RAM, 256 MB - 32 GB -----------------
        var  tuning       = _settings.Tuning;
        long bufferPoolMb = tuning.DbBufferPoolMb > 0
            ? Math.Clamp(tuning.DbBufferPoolMb, 128, (long)Math.Max(256, totalRamMb * 80 / 100))
            : Math.Clamp(totalRamMb * 40 / 100, 256, 32_768);

        int poolInstances = Math.Clamp((int)(bufferPoolMb / 1024), 1,
                                        Math.Min(cpuCores, 64));
        if (poolInstances < 1) poolInstances = 1;

        long redoLogMb   = Math.Clamp(bufferPoolMb / 4, 256, 8_192);
        long logBufferMb = Math.Clamp(bufferPoolMb / 20, 16, 256);
        long tmpTableMb  = Math.Clamp(totalRamMb * 5 / 100, 64, 2_048);

        int maxConnections  = tuning.DbMaxConnections > 0
            ? Math.Clamp(tuning.DbMaxConnections, 10, 100_000)
            : Math.Clamp(cpuCores * 100,  200, 5_000);
        int threadCacheSize = Math.Clamp(cpuCores * 50,   200, 2_000);
        int readIoThreads   = Math.Clamp(cpuCores / 2,    4,   64);
        int writeIoThreads  = Math.Clamp(cpuCores / 4,    2,   32);
        int pageCleaners    = Math.Clamp(poolInstances,   1,   64);
        int tableOpenCache  = Math.Clamp(cpuCores * 200,  2_000, 65_536);
        int tableDefCache   = Math.Clamp(tableOpenCache / 2, 1_000, 20_000);
        int cacheInstances  = Math.Clamp(cpuCores,         1,   16);
        int lruScanDepth    = Math.Clamp(cpuCores * 256,   512, 4_096);
        int ioCapacity      = Math.Clamp(cpuCores * 200, 1_000, 6_000);
        int ioCapacityMax   = ioCapacity * 2;

        string dbDirFwd  = DbDir.Replace('\\', '/');
        string logDirFwd = LogDir.Replace('\\', '/');

        var ini = new StringBuilder();
        ini.AppendLine("# MySQL -- generated by Trion Control Panel (Settings > Infrastructure)");
        ini.AppendLine($"# System: {totalRamMb:N0} MB RAM  |  {cpuCores} CPU threads");
        ini.AppendLine($"# InnoDB buffer pool: {bufferPoolMb:N0} MB ({(tuning.DbBufferPoolMb > 0 ? "set in Trion" : "40 % of RAM")})");
        ini.AppendLine();
        ini.AppendLine("[client]");
        ini.AppendLine($"port={MySqlPort}");
        ini.AppendLine("default-character-set=utf8mb4");
        ini.AppendLine();
        ini.AppendLine("[mysqld]");
        ini.AppendLine();
        ini.AppendLine("# -- Paths --------------------------------------------------------");
        ini.AppendLine($"""basedir="{dbDirFwd}" """.TrimEnd());
        ini.AppendLine($"""datadir="{dbDirFwd}/data" """.TrimEnd());
        ini.AppendLine();
        ini.AppendLine("# -- Network ------------------------------------------------------");
        ini.AppendLine($"port={MySqlPort}");
        ini.AppendLine($"bind-address={(tuning.DbAllowRemote ? "0.0.0.0" : "127.0.0.1")}");
        ini.AppendLine($"max_allowed_packet={Math.Clamp(tuning.DbMaxPacketMb > 0 ? tuning.DbMaxPacketMb : 512, 1, 1024)}M");
        ini.AppendLine("back_log=1024");
        ini.AppendLine("net_buffer_length=512K");
        ini.AppendLine();
        ini.AppendLine("# -- Character set ------------------------------------------------");
        ini.AppendLine("character-set-server=utf8mb4");
        ini.AppendLine("collation-server=utf8mb4_0900_ai_ci");
        ini.AppendLine();
        ini.AppendLine("# -- Security ----------------------------------------------------");
        ini.AppendLine("secure-file-priv=\"\"");
        ini.AppendLine();
        ini.AppendLine("# -- Connections -------------------------------------------------");
        ini.AppendLine($"max_connections={maxConnections}");
        ini.AppendLine($"thread_cache_size={threadCacheSize}");
        ini.AppendLine();
        ini.AppendLine($"# – InnoDB memory ({bufferPoolMb:N0} MB of {totalRamMb:N0} MB RAM) ------------------");
        ini.AppendLine($"innodb_buffer_pool_size={FormatMb(bufferPoolMb)}");
        ini.AppendLine($"innodb_buffer_pool_instances={poolInstances}");
        ini.AppendLine($"innodb_log_buffer_size={FormatMb(logBufferMb)}");
        ini.AppendLine($"innodb_redo_log_capacity={FormatMb(redoLogMb)}");
        ini.AppendLine();
        ini.AppendLine("# -- InnoDB IO ----------------------------------------------------");
        ini.AppendLine($"innodb_read_io_threads={readIoThreads}");
        ini.AppendLine($"innodb_write_io_threads={writeIoThreads}");
        ini.AppendLine($"innodb_page_cleaners={pageCleaners}");
        ini.AppendLine($"innodb_io_capacity={ioCapacity}");
        ini.AppendLine($"innodb_io_capacity_max={ioCapacityMax}");
        ini.AppendLine("innodb_flush_neighbors=0");
        ini.AppendLine("innodb_flush_log_at_trx_commit=2");
        ini.AppendLine($"innodb_lru_scan_depth={lruScanDepth}");
        ini.AppendLine("innodb_adaptive_hash_index=ON");
        ini.AppendLine();
        ini.AppendLine("# -- Table caches -------------------------------------------------");
        ini.AppendLine($"table_open_cache={tableOpenCache}");
        ini.AppendLine($"table_definition_cache={tableDefCache}");
        ini.AppendLine($"table_open_cache_instances={cacheInstances}");
        ini.AppendLine();
        ini.AppendLine("# -- Temporary tables ---------------------------------------------");
        ini.AppendLine($"tmp_table_size={FormatMb(tmpTableMb)}");
        ini.AppendLine($"max_heap_table_size={FormatMb(tmpTableMb)}");
        ini.AppendLine();
        ini.AppendLine("# -- Per-session buffers (small -- multiplied by max_connections) --");
        ini.AppendLine("join_buffer_size=512K");
        ini.AppendLine("sort_buffer_size=512K");
        ini.AppendLine("read_buffer_size=256K");
        ini.AppendLine("read_rnd_buffer_size=512K");
        ini.AppendLine();
        ini.AppendLine("# -- Storage engine -----------------------------------------------");
        ini.AppendLine("default-storage-engine=INNODB");
        ini.AppendLine();
        ini.AppendLine("# -- SQL behaviour ------------------------------------------------");
        ini.AppendLine("sql_mode=STRICT_TRANS_TABLES,ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION");
        ini.AppendLine();
        ini.AppendLine("# -- Logging ------------------------------------------------------");
        ini.AppendLine($"log_error=\"{logDirFwd}/mysql_error.log\"");
        ini.AppendLine("slow_query_log=1");
        ini.AppendLine($"slow_query_log_file=\"{logDirFwd}/mysql_slow.log\"");
        ini.AppendLine("long_query_time=2");
        ini.AppendLine("log_queries_not_using_indexes=0");
        ini.AppendLine("general_log=0");
        ini.AppendLine($"general_log_file=\"{logDirFwd}/mysql_general.log\"");
        ini.AppendLine();
        ini.AppendLine("# -- Monitoring ---------------------------------------------------");
        ini.AppendLine("performance_schema=ON");
        ini.AppendLine();
        ini.AppendLine("[mysqld_safe]");
        ini.AppendLine("open-files-limit=65535");

        // Must use UTF-8 WITHOUT BOM -- MySQL's config parser aborts on the 3-byte
        // BOM that Encoding.UTF8 emits, reporting "option without preceding group".
        File.WriteAllText(MyIniPath, ini.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    // -- System MySQL detection + configuration --------------------------------

    private static bool IsPort3306InUse()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == MySqlPort);
        }
        catch { return false; }
    }

    private static async Task<bool> IsPhoenixUserReadyAsync(CancellationToken ct)
    {
        try
        {
            var csb = new MySqlConnectionStringBuilder
            {
                Server            = "127.0.0.1",
                Port              = MySqlPort,
                UserID            = "phoenix",
                Password          = "phoenix",
                ConnectionTimeout = 5,
                SslMode           = MySqlSslMode.None,
            };
            await using var conn = new MySqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            return true;
        }
        catch { return false; }
    }

    private static IEnumerable<string> SplitSqlStatements(string sql) =>
        sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Where(s => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("--"));

    private async Task ConfigureForSystemMySqlAsync(CancellationToken ct)
    {
        Report("System MySQL detected on port 3306 — configuring Trion to use it...");

        // If the 'phoenix' user already works, a previous setup run completed OK.
        if (await IsPhoenixUserReadyAsync(ct))
        {
            Report("System MySQL already has the 'phoenix' user — ready.");
            _settings.DBInstalled      = true;
            // Ensure CreateDatabasesAsync can connect as root with the right password.
            if (string.IsNullOrWhiteSpace(_settings.MySqlAdminPassword))
                _settings.MySqlAdminPassword = MySqlInitSql.SystemRootPassword;
            _settings.Save();
            StatusChanged?.Invoke(true);
            Notify("System MySQL is ready.");
            return;
        }

        // Attempt to run setup SQL as root.
        // Try empty password first (fresh installs), then our known system root password
        // (in case Trion already ran setup once before the phoenix user was ready).
        bool setupOk = false;
        try
        {
            Report("Configuring system MySQL root password and 'phoenix' user...");
            MySqlConnection? conn = null;
            foreach (var pwd in new[] { "", MySqlInitSql.SystemRootPassword })
            {
                try
                {
                    var csb = new MySqlConnectionStringBuilder
                    {
                        Server            = "127.0.0.1",
                        Port              = MySqlPort,
                        UserID            = "root",
                        Password          = pwd,
                        ConnectionTimeout = 5,
                        SslMode           = MySqlSslMode.None,
                    };
                    conn = new MySqlConnection(csb.ConnectionString);
                    await conn.OpenAsync(ct);
                    break;
                }
                catch { conn?.Dispose(); conn = null; }
            }

            if (conn is null)
                throw new InvalidOperationException("Could not connect to MySQL as root (tried empty password and known system password).");

            await using (conn)
            {
                foreach (var stmt in SplitSqlStatements(MySqlInitSql.SystemMySqlSetup))
                {
                    await using var cmd = new MySqlCommand(stmt, conn);
                    try { await cmd.ExecuteNonQueryAsync(ct); }
                    catch (MySqlException ex) when (ex.Number is 1396 or 1007 or 1050 or 1060 or 1061)
                    { /* user already exists — idempotent */ }
                }
            }

            setupOk = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not run system MySQL setup.");
        }

        if (setupOk)
        {
            Report("System MySQL configured with Trion databases and 'phoenix' user.");
            Notify("System MySQL configured successfully.");
        }
        else
        {
            Report("Could not auto-configure system MySQL (root password unknown). " +
                   "Please ensure a 'phoenix'@'localhost' user with password 'phoenix' exists.");
            Notify("System MySQL found — please configure the 'phoenix' user manually if not done already.");
        }

        _settings.DBInstalled      = true;
        // Save the system root password so CreateDatabasesAsync can connect as root later.
        if (setupOk && string.IsNullOrWhiteSpace(_settings.MySqlAdminPassword))
            _settings.MySqlAdminPassword = MySqlInitSql.SystemRootPassword;
        _settings.Save();
        StatusChanged?.Invoke(true);
    }

    // -- Download --------------------------------------------------------------

    private async Task<string> DownloadMySqlAsync(CancellationToken ct)
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"mysql-{MySqlVersion}-winx64.zip");

        if (File.Exists(zipPath))
        {
            if (IsValidZip(zipPath))
            {
                Report("Found cached MySQL download, resuming extract...");
                return zipPath;
            }

            Report("Cached download is corrupt – deleting and re-downloading...");
            File.Delete(zipPath);
        }

        // From MySQL's own CDN. Docker Hub's tag list names the current 8.4.x LTS point release, so
        // this never needs a manual version bump -- MySQL itself has no "latest" alias URL or API,
        // but Oracle's official "library/mysql" image tags track releases reliably. Falls back to the
        // hardcoded ExternalLinks.MySqlCdnDownload if discovery fails for any reason (offline,
        // Docker Hub down, unexpected response shape).
        var discoveredVersion = await DiscoverLatestMySqlCdnVersionAsync(ct);
        var cdnUrl = discoveredVersion is not null
            ? $"https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-{discoveredVersion}-winx64.zip"
            : ExternalLinks.MySqlCdnDownload;

        // Up to 3 attempts in case of mid-transfer stall
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            Report(attempt == 1
                ? $"Downloading MySQL {discoveredVersion ?? MySqlVersion}..."
                : $"MySQL download stalled – retry {attempt}/{maxAttempts}...");

            bool cdnOk = await TryDownloadFromUrlAsync(cdnUrl, zipPath, addApiKey: false, ct);
            if (cdnOk) break;

            if (attempt == maxAttempts)
                throw new InvalidOperationException(
                    $"MySQL download failed after {maxAttempts} attempts. Check your connection and try again.");
        }

        return zipPath;
    }

    /// <summary>
    /// Queries Docker Hub's public tag API for the official "library/mysql" image and returns
    /// the highest plain "8.4.N" tag (no OS/variant suffix), or null if the lookup fails for any
    /// reason. Best-effort only -- callers must fall back to a hardcoded version on null.
    /// </summary>
    private static async Task<string?> DiscoverLatestMySqlCdnVersionAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var resp = await Http.GetAsync(
                "https://hub.docker.com/v2/repositories/library/mysql/tags?name=8.4&page_size=100",
                cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

            if (!doc.RootElement.TryGetProperty("results", out var results)) return null;

            Version? best = null;
            string?  bestTag = null;

            foreach (var item in results.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                // Only plain "8.4.<patch>" tags -- skip "8.4", "8.4-oracle", "8.4.11-oraclelinux9", etc.
                if (name is null || !name.StartsWith("8.4.", StringComparison.Ordinal)) continue;
                if (!name[4..].All(char.IsDigit)) continue;
                if (!Version.TryParse(name, out var v)) continue;

                if (best is null || v > best) { best = v; bestTag = name; }
            }

            return bestTag;
        }
        catch
        {
            return null; // offline / Docker Hub unavailable / unexpected response shape
        }
    }

    private async Task<bool> TryDownloadFromUrlAsync(string url, string destPath, bool addApiKey, CancellationToken ct)
    {
        try
        {
            await DownloadFromUrlAsync(url, destPath, addApiKey, ct);
            return true;
        }
        catch
        {
            if (File.Exists(destPath)) File.Delete(destPath);
            return false;
        }
    }

    private async Task DownloadFromUrlAsync(string url, string destPath, bool addApiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (addApiKey)
        {
            var key = await _host.GetActiveApiKeyAsync(ct);
            if (!string.IsNullOrEmpty(key))
                req.Headers.TryAddWithoutValidation("X-API-Key", key);
        }
        using var response = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? -1L;

        var initial = new DownloadProgress(0, totalBytes, 0, null, 0);
        CurrentDownload = initial;
        DownloadProgressChanged?.Invoke(initial);

        await using var networkStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream    = new FileStream(destPath, FileMode.Create,
                                                       FileAccess.Write, FileShare.None,
                                                       bufferSize: 81_920, useAsync: true);
        var  buffer     = new byte[81_920];
        long downloaded = 0L;
        int  read;

        var    sw            = Stopwatch.StartNew();
        long   windowBytes   = 0L;
        long   windowStartMs = 0L;
        double speedBps      = 0;

        // Stall detection: reset to 30 s after every successful chunk
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stallCts.CancelAfter(TimeSpan.FromSeconds(30));

        while ((read = await networkStream.ReadAsync(buffer, stallCts.Token)) > 0)
        {
            stallCts.CancelAfter(TimeSpan.FromSeconds(30)); // reset stall timer
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            downloaded  += read;
            windowBytes += read;

            long elapsedMs = sw.ElapsedMilliseconds;
            long windowMs  = elapsedMs - windowStartMs;

            if (windowMs >= 500)
            {
                speedBps      = windowBytes * 1000.0 / windowMs;
                windowBytes   = 0;
                windowStartMs = elapsedMs;

                int       pct = totalBytes > 0 ? (int)(downloaded * 100 / totalBytes) : 0;
                TimeSpan? eta = totalBytes > 0 && speedBps > 0
                    ? TimeSpan.FromSeconds((totalBytes - downloaded) / speedBps)
                    : null;

                var progress = new DownloadProgress(downloaded, totalBytes, speedBps, eta, pct);
                CurrentDownload = progress;
                DownloadProgressChanged?.Invoke(progress);
                Report(BuildDownloadMessage(downloaded, totalBytes, speedBps, eta, pct));
            }
        }

        CurrentDownload = null;
        DownloadProgressChanged?.Invoke(null);
    }

    private string BuildDownloadMessage(
        long downloaded, long total, double speedBps, TimeSpan? eta, int pct)
    {
        string size  = total > 0
            ? $"{FormatBytes(downloaded)} / {FormatBytes(total)} ({pct}%)"
            : FormatBytes(downloaded);
        string speed = $"{FormatBytes((long)speedBps)}/s";
        string time  = eta.HasValue ? $"ETA {eta.Value:mm\\:ss}" : "ETA --";
        return $"Downloading MySQL {MySqlVersion}...  {size}  *  {speed}  *  {time}";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:F1} GB",
        >= 1_048_576     => $"{bytes / 1_048_576.0:F1} MB",
        >= 1_024         => $"{bytes / 1_024.0:F0} KB",
        _                => $"{bytes} B",
    };

    // -- Extract ---------------------------------------------------------------

    private void ExtractMySql(string zipPath)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mysql_extract_{Guid.NewGuid():N}");

        try
        {
            Report("Extracting archive (this may take a moment)...");
            try
            {
                ZipFile.ExtractToDirectory(zipPath, tempDir, overwriteFiles: true);
            }
            catch (InvalidDataException)
            {
                // ZIP is corrupt -- delete it so the next run re-downloads a fresh copy
                try { File.Delete(zipPath); } catch { /* best effort */ }
                throw new InvalidDataException(
                    "The downloaded MySQL archive is corrupt and has been deleted. " +
                    "Please restart the application to re-download.");
            }

            var extractedRoot = Directory.GetDirectories(tempDir).FirstOrDefault()
                ?? throw new DirectoryNotFoundException(
                    "Unexpected MySQL ZIP layout – cannot find root folder.");

            Report("Copying files to database/ folder...");
            Directory.CreateDirectory(DbDir);

            foreach (var dir in Directory.GetDirectories(extractedRoot, "*",
                                                          SearchOption.AllDirectories))
                Directory.CreateDirectory(dir.Replace(extractedRoot, DbDir));

            foreach (var file in Directory.GetFiles(extractedRoot, "*",
                                                     SearchOption.AllDirectories))
                File.Move(file, file.Replace(extractedRoot, DbDir), overwrite: true);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // -- Initialize data directory ---------------------------------------------

    private static async Task InitializeDataDirectoryAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName              = MysqldExe,
            Arguments             = $"--defaults-file=\"{MyIniPath}\" --initialize-insecure",
            RedirectStandardError = true,
            UseShellExecute       = false,
            CreateNoWindow        = true,
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch mysqld for initialization.");

        // Read stderr concurrently -- prevents pipe-buffer deadlock
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var stderr = await stderrTask;

        // MySQL exits with code 0 even on config errors (e.g. BOM in my.ini).
        // Always validate that the data directory was actually created.
        if (proc.ExitCode != 0 || !Directory.Exists(DataDir))
        {
            string detail = string.IsNullOrWhiteSpace(stderr)
                ? "(no stderr output – possible config file or DLL issue)"
                : stderr.Trim();
            throw new InvalidOperationException(
                $"mysqld --initialize-insecure failed (exit {proc.ExitCode}, " +
                $"data dir created: {Directory.Exists(DataDir)}):\n{detail}");
        }
    }

    // -- Start mysqld process (internal -- for first-run user setup only) --------

    /// <summary>
    /// Starts mysqld and wires up stderr capture via <c>BeginErrorReadLine</c>.
    /// The returned <paramref name="stderrCapture"/> accumulates lines written to
    /// stderr so we can include them in error messages without a pipe-buffer deadlock
    /// (BeginErrorReadLine drains the pipe asynchronously regardless of read rate).
    /// </summary>
    private static Process StartMysqldProcess(out StringBuilder stderrCapture)
    {
        var capture = new StringBuilder();
        stderrCapture = capture;

        var psi = new ProcessStartInfo
        {
            FileName              = MysqldExe,
            Arguments             = $"--defaults-file=\"{MyIniPath}\" --no-monitor",
            UseShellExecute       = false,
            CreateNoWindow        = true,
            RedirectStandardError = true,  // drained via BeginErrorReadLine -- no deadlock
        };

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start mysqld process.");

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null && capture.Length < 16_384)  // cap at 16 KB
                capture.AppendLine(e.Data);
        };
        proc.BeginErrorReadLine();

        return proc;
    }

    // -- Wait for MySQL to accept TCP connections -------------------------------

    private static async Task WaitForMysqlAsync(Process proc, StringBuilder stderrCapture,
                                                CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            // Fail fast -- no point waiting 90 s if mysqld already crashed
            if (proc.HasExited)
            {
                // Give BeginErrorReadLine's async callback a moment to flush
                await Task.Delay(200, CancellationToken.None);

                string stderr = stderrCapture.ToString().Trim();
                string logTail = ReadMySqlErrorLogTail(30);

                throw new InvalidOperationException(
                    $"mysqld exited unexpectedly (exit code {proc.ExitCode}).\n" +
                    $"Captured stderr:\n{(string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr)}\n" +
                    $"MySQL error log (last 30 lines):\n{logTail}");
            }

            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("127.0.0.1", MySqlPort, ct);
                await Task.Delay(1_000, ct);
                return;
            }
            catch (SocketException) { /* not ready yet */ }

            await Task.Delay(500, ct);
        }

        string tailOnTimeout = ReadMySqlErrorLogTail(20);
        throw new TimeoutException(
            $"MySQL did not accept connections within 90 seconds.\n" +
            $"MySQL error log (last 20 lines):\n{tailOnTimeout}");
    }

    /// <summary>
    /// Reads the last <paramref name="lines"/> lines of the MySQL error log.
    /// Returns a short message if the log cannot be read.
    /// </summary>
    private static string ReadMySqlErrorLogTail(int lines)
    {
        try
        {
            string logPath = Path.Combine(LogDir, "mysql_error.log");
            if (!File.Exists(logPath)) return "(error log not found)";

            // Read without locking the file so mysqld can still write to it
            using var fs     = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var all = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join('\n', all.TakeLast(lines));
        }
        catch (Exception ex)
        {
            return $"(could not read error log: {ex.Message})";
        }
    }

    // -- First-run MySQL initialization ----------------------------------------

    /// <summary>
    /// Runs <see cref="MySqlInitSql.FirstRunSetup"/> against the freshly-initialized
    /// MySQL instance (root has no password after <c>--initialize-insecure</c>).
    ///
    /// This single call:
    ///   * Secures the root account
    ///   * Creates the 'phoenix' application user
    ///   * Grants phoenix full privileges (databases are created on demand per repack)
    /// </summary>
    private static async Task CreatePhoenixUserAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = MysqlExe,
            Arguments              = $"--user=root --host=127.0.0.1 --port={MySqlPort} --protocol=TCP",
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch mysql.exe for initialization.");

        await proc.StandardInput.WriteLineAsync(MySqlInitSql.FirstRunSetup);
        proc.StandardInput.Close();

        // Drain both streams concurrently -- reading after WaitForExitAsync can deadlock
        // if the process fills the pipe buffer before it exits.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                $"MySQL initialization failed (exit {proc.ExitCode}): {stderr}");
    }

    // -- Hardware helpers ------------------------------------------------------

    private static long GetTotalPhysicalRamMb()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            long mb = info.TotalAvailableMemoryBytes / (1024L * 1024L);
            return mb > 0 ? mb : 4_096;
        }
        catch
        {
            return 4_096;
        }
    }

    private static string FormatMb(long mb) =>
        mb >= 1024 && mb % 1024 == 0 ? $"{mb / 1024}G" : $"{mb}M";

    /// <summary>
    /// Checks that the file is at least 1 MB and starts with the ZIP magic bytes (PK\x03\x04).
    /// Guards against cached partial downloads or HTML error pages saved as .zip.
    /// </summary>
    private static bool IsValidZip(string path)
    {
        const long minSize = 1 * 1024 * 1024; // 1 MB

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < minSize) return false;

            Span<byte> magic = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Read(magic) == 4
                && magic[0] == 0x50   // 'P'
                && magic[1] == 0x4B   // 'K'
                && magic[2] == 0x03
                && magic[3] == 0x04;
        }
        catch
        {
            return false;
        }
    }
}
