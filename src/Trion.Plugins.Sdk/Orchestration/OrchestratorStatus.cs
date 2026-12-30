namespace Trion.Plugins.Sdk.Orchestration;

public enum ProcessState { Stopped, Running, Starting, Stopping, Crashed, Restarting }

public sealed record OrchestratorStatus(
    string ProfileId,
    ProcessState State,
    int? Pid,
    DateTimeOffset? StartedAt,
    int RestartCount,
    string? LastError = null);

public enum ServerRole { World, Auth }

/// <summary>A server the host can start, derived from an installed repack.</summary>
public sealed record ServerProfile(
    string     Id,
    string     DisplayName,
    ServerRole Role,
    string     RepackSlug,
    string     RepackName);
