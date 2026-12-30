using System.Text.Json.Serialization;

namespace Trion.Core.Plugins;

/// <summary>One module of Phoenix's store: GET /api/v1/modules (plans/phoenix-api.md).</summary>
public sealed record PluginStoreEntry(
    [property: JsonPropertyName("slug")]         string  Slug,
    [property: JsonPropertyName("name")]         string  Name,
    [property: JsonPropertyName("version")]      string  Version,
    [property: JsonPropertyName("description")]  string  Description,
    [property: JsonPropertyName("author")]       string  Author,
    [property: JsonPropertyName("icon_url")]     string? IconUrl,
    /// <summary>Phoenix's tier name; Trion.Web's PluginStoreService turns it into Trion's ("free" for anyone).</summary>
    [property: JsonPropertyName("min_tier")]     string  MinTier,
    [property: JsonPropertyName("size")]         long    FileSize,
    [property: JsonPropertyName("published_at")] string  CreatedAt,
    [property: JsonPropertyName("min_sdk")]      string? MinSdk    = null,
    [property: JsonPropertyName("updated_at")]   string? UpdatedAt = null,
    // "beta" when this is the module's beta release (a store asked with ?channel=beta)
    [property: JsonPropertyName("channel")]      string? Channel   = null,
    // The systems it runs on ("linux", "windows"); empty = every system (SDK 2.6)
    [property: JsonPropertyName("platforms")]    List<string>? Platforms = null,
    // True when the key's tier is below MinTier: listed, but the download is refused
    [property: JsonPropertyName("locked")]       bool    Locked = false,
    [property: JsonPropertyName("notes")]        string? Notes  = null,
    // The slugs of the modules it needs (module.json "requires", SDK 2.8); missing = none. Installed with it.
    [property: JsonPropertyName("requires")]     List<string>? Requires = null
);

public sealed record PluginStoreResponse(
    [property: JsonPropertyName("channel")] string?                Channel,
    [property: JsonPropertyName("modules")] List<PluginStoreEntry> Modules
);
