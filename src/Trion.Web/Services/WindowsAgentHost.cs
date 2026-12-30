using System.Diagnostics;
using Microsoft.Extensions.Options;
using Trion.Core.Agent;
using Trion.Core.Logging;

namespace Trion.Web.Services;

/// <summary>
/// Windows: keeps Trion Agent running. Game servers are started through the agent, and on Windows
/// nothing else starts it (Linux has its own unit, trion-agent.service), so Trion runs the copy in
/// its <c>agent</c> folder itself: started with Trion, started again when it ends, stopped with Trion.
/// An agent that already answers (one started by hand while developing) is left alone.
/// The key both sides sign with is handed over in the environment, so they always agree.
/// </summary>
public sealed class WindowsAgentHost : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private readonly AgentClientOptions _options;
    private readonly ILogger            _log;
    private Process?                    _agent;
    private bool                        _saidMissing;

    public WindowsAgentHost(IOptions<AgentClientOptions> options, TrionLogger trionLogger)
    {
        _options = options.Value;
        _log     = trionLogger.CreateLogger(nameof(WindowsAgentHost));
    }

    /// <summary>Where the Windows package keeps the agent.</summary>
    public static string AgentPath => Path.Combine(AppContext.BaseDirectory, "agent", "Trion.Agent.exe");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { EnsureRunning(); }
                catch (Exception ex) { _log.LogError(ex, "Trion Agent could not be started."); }
                await Task.Delay(CheckEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void EnsureRunning()
    {
        if (_agent is { HasExited: false }) return;
        if (_agent is not null)
        {
            _log.LogWarning("Trion Agent ended (exit code {Code}); starting it again.", _agent.ExitCode);
            _agent.Dispose();
            _agent = null;
        }

        // No key before setup has run: the agent would refuse every command
        if (string.IsNullOrWhiteSpace(_options.HmacSharedKey)) return;
        if (File.Exists($@"\\.\pipe\{_options.PipeName}")) return;   // one is answering already

        if (!File.Exists(AgentPath))
        {
            if (!_saidMissing)
                _log.LogError("Trion Agent is missing ({Path}): game servers cannot be started. Install Trion again.", AgentPath);
            _saidMissing = true;
            return;
        }

        var start = new ProcessStartInfo(AgentPath)
        {
            WorkingDirectory = Path.GetDirectoryName(AgentPath)!,
            UseShellExecute  = false,
            CreateNoWindow   = true,
        };
        start.Environment["Agent__HmacSharedKey"] = _options.HmacSharedKey;
        start.Environment["Agent__PipeName"]      = _options.PipeName;

        _agent = Process.Start(start);
        _log.LogInformation("Trion Agent started (PID {Pid}).", _agent?.Id);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            // Only the agent itself: the game servers it started keep running
            if (_agent is { HasExited: false }) _agent.Kill();
        }
        catch (Exception ex) { _log.LogWarning("Trion Agent could not be stopped: {Message}", ex.Message); }
        _agent?.Dispose();
    }
}
