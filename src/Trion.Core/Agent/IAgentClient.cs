using Trion.Core.Abstractions.Services;

namespace Trion.Core.Agent;

public interface IAgentClient
{
    Task<LaunchResult> LaunchProcessAsync(
        LaunchRequest request,
        string? pnToken = null,
        CancellationToken ct = default);

    Task<bool> KillProcessAsync(int pid, DateTimeOffset expectedStartTime, CancellationToken ct = default);

    Task<ServiceStatus> GetServiceStatusAsync(string serviceName, CancellationToken ct = default);
    Task<bool> StartServiceAsync(string serviceName, CancellationToken ct = default);
    Task<bool> StopServiceAsync(string serviceName, CancellationToken ct = default);
    Task<bool> RestartServiceAsync(string serviceName, CancellationToken ct = default);

    Task<bool> IsProcessAliveAsync(int pid, DateTimeOffset expectedStartTime, CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default);

    /// <summary>Linux: apt/dnf through the agent (Settings → Infrastructure). Null when the agent is unreachable.</summary>
    Task<PackageResponse?> RunPackageCommandAsync(PackageCommand command, CancellationToken ct = default) =>
        Task.FromResult<PackageResponse?>(null);

    /// <summary>Linux: writes MySQL / PHP / nginx configuration or the TLS certificate through the agent.</summary>
    Task<InfraConfigResponse?> WriteInfraConfigAsync(InfraConfigCommand command, CancellationToken ct = default) =>
        Task.FromResult<InfraConfigResponse?>(null);

    /// <summary>Linux: reads or changes firewalld / ufw through the agent (Firewall module). Null when the agent is unreachable.</summary>
    Task<FirewallResponse?> RunFirewallCommandAsync(FirewallCommand command, CancellationToken ct = default) =>
        Task.FromResult<FirewallResponse?>(null);

    /// <summary>Linux: reads or changes fail2ban through the agent (Fail2ban module). Null when the agent is unreachable.</summary>
    Task<Fail2banResponse?> RunFail2banCommandAsync(Fail2banCommand command, CancellationToken ct = default) =>
        Task.FromResult<Fail2banResponse?>(null);

    /// <summary>Linux: builds a repack from git through the agent (Repack Builder module). Null when the agent is unreachable.</summary>
    Task<RepackBuildResponse?> RunRepackBuildCommandAsync(RepackBuildCommand command, CancellationToken ct = default) =>
        Task.FromResult<RepackBuildResponse?>(null);
}
