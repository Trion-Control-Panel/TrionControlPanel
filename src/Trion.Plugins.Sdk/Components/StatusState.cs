namespace Trion.Plugins.Sdk.Components;

/// <summary>
/// A state as the host shows it, in the theme's status colours: green (Up), red (Down),
/// amber (Busy), grey (Neutral) or blue (Info, SDK 2.6). Used by <see cref="StatusCard"/> and
/// <see cref="StatusBadge"/>; get one for a server, service or log level with the SDK's
/// <c>ToStatus()</c> / <c>Describe()</c> extensions instead of mapping it yourself.
/// </summary>
public enum StatusState { Up, Down, Busy, Neutral, Info }

/// <summary>A state with the words for it, e.g. (Up, "Running 2h 5m"). SDK 2.6.</summary>
public sealed record StatusInfo(StatusState State, string Text);
