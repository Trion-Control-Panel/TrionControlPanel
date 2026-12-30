namespace Trion.Plugins.Sdk.Infrastructure;

/// <summary>
/// A copy of a service's program that runs while Trion does not keep track of it: one the Trion before an update
/// left running, one started by hand, or another installation's (a MySQL Server of its own). Starting Trion's copy
/// next to it fails (the port and the data folder are taken), so the person chooses: adopt it, or stop it and start
/// Trion's. SDK 2.13.
/// </summary>
/// <param name="ProcessId">The process id.</param>
/// <param name="Name">The program's name ("mysqld").</param>
/// <param name="Path">The program's full path, when Trion may read it.</param>
/// <param name="IsTrionsOwn">True when it is the program Trion installed (the same file Start would run).</param>
/// <param name="StartedAt">When it started, when Trion may read it.</param>
public sealed record UnmanagedProcess(int ProcessId, string Name, string? Path, bool IsTrionsOwn, DateTime? StartedAt);
