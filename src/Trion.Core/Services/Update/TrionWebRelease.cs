using System.Text.Json.Serialization;

namespace Trion.Core.Services.Update;

/// <summary>Deserialized from GET /api/v1/trion/update (plans/phoenix-api.md).</summary>
public sealed record TrionWebRelease(
    [property: JsonPropertyName("version")]      string Version,
    [property: JsonPropertyName("channel")]      string Channel,
    [property: JsonPropertyName("os")]           string Os,
    [property: JsonPropertyName("download_url")] string DownloadUrl,
    [property: JsonPropertyName("file_size")]    long   FileSize,
    [property: JsonPropertyName("notes")]        string Notes,
    [property: JsonPropertyName("released_at")]  DateTimeOffset ReleasedAt,
    // Base64 RSA-PSS signature from tools/Trion.ReleaseSigner -- see ReleaseSignature.
    [property: JsonPropertyName("signature")]    string? Signature = null);
