using System.Text.Json.Serialization;

namespace Trion.Core.Services.Repack;

/// <summary>One catalog entry returned by GET /api/v1/repacks (plans/phoenix-api.md).</summary>
public sealed class RepackCatalogEntry
{
    /// <summary>
    /// What <see cref="DownloadUrl"/> holds for a repack with a published build. Phoenix hands out no lasting link:
    /// <see cref="RepackInstaller"/> asks POST /repacks/{slug}/download (which spends the points) at install.
    /// </summary>
    public const string PhoenixDownload = "phoenix:download";

    [JsonPropertyName("slug")]              public string Slug             { get; init; } = "";
    [JsonPropertyName("name")]              public string Name             { get; init; } = "";
    [JsonPropertyName("emulator_id")]       public string EmulatorId       { get; init; } = "";
    [JsonPropertyName("emulator_name")]     public string EmulatorName     { get; init; } = "";
    [JsonPropertyName("expansion")]         public string Expansion        { get; init; } = "";
    /// <summary>The tier it needs, as Trion names it ("free": anyone).</summary>
    [JsonPropertyName("access_type")]       public string AccessType       { get; init; } = "free";
    [JsonPropertyName("branch")]            public string Branch           { get; init; } = "master";
    [JsonPropertyName("server_executable")] public string ServerExecutable { get; init; } = "worldserver.exe";
    [JsonPropertyName("auth_executable")]   public string AuthExecutable   { get; init; } = "authserver.exe";
    /// <summary>The published build's version; empty while none is published.</summary>
    [JsonPropertyName("version")]           public string? Version         { get; init; }
    /// <summary>A newer build still in testing (testers and admins only).</summary>
    [JsonPropertyName("tester_version")]    public string? TesterVersion   { get; init; }
    [JsonPropertyName("size")]              public long?   Size            { get; init; }
    [JsonPropertyName("locked")]            public bool    Locked          { get; init; }
    /// <summary><see cref="PhoenixDownload"/> when a build can be installed, else null (set by RepackInstaller).</summary>
    [JsonIgnore]                            public string? DownloadUrl     { get; init; }
    /// <summary>Total number of times this repack has been downloaded through Phoenix.</summary>
    [JsonPropertyName("download_count")]    public int    DownloadCount    { get; init; }
}
