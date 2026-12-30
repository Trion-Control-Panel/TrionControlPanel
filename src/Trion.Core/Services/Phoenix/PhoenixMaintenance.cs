using System.Text.Json;

namespace Trion.Core.Services.Phoenix;

/// <summary>What of Flying Phoenix is closed for maintenance right now.</summary>
public enum PhoenixMaintenanceKind
{
    None,
    /// <summary>Only the website: Trion's API still answers.</summary>
    Website,
    /// <summary>The API too: sign-in, the store, downloads and update checks do not work until it is back.</summary>
    Api,
}

/// <summary>
/// Whether Flying Phoenix is in maintenance, as its API says: a call answered 503 with <c>error: "maintenance"</c>
/// (the API is paused), or any answer carrying the header <c>X-Phoenix-Maintenance: website</c> (only the website
/// is closed). The heartbeat tells it every 90 seconds (<see cref="PhoenixHeartbeatWorker"/>), so every page can
/// say so (Layout/PhoenixMaintenanceBanner) and nobody takes it for a fault of their Trion.
/// </summary>
public sealed class PhoenixMaintenance
{
    public const string Header        = "X-Phoenix-Maintenance";
    public const string MessageHeader = "X-Phoenix-Maintenance-Message";

    private readonly object _lock = new();

    public PhoenixMaintenanceKind Kind { get; private set; }

    /// <summary>The words Phoenix's admin wrote for it, when there are any.</summary>
    public string? Message { get; private set; }

    /// <summary>The state changed (maintenance began, ended, or its kind or message changed).</summary>
    public event Action? Changed;

    /// <summary>Reads the state from an answer of Phoenix's API. An answer that says nothing of it ends maintenance.</summary>
    public async Task ObserveAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        var kind = PhoenixMaintenanceKind.None;
        string? message = null;

        if ((int)response.StatusCode == 503)
        {
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("error", out var error) && error.GetString() == "maintenance")
                {
                    kind = PhoenixMaintenanceKind.Api;
                    if (json.RootElement.TryGetProperty("message", out var text)) message = text.GetString();
                }
            }
            catch (JsonException) { /* a 503 of something in between (a proxy): not Phoenix's maintenance */ }
        }
        else if (response.Headers.TryGetValues(Header, out var values) && values.FirstOrDefault() == "website")
        {
            kind = PhoenixMaintenanceKind.Website;
            if (response.Headers.TryGetValues(MessageHeader, out var texts))
                message = Uri.UnescapeDataString(texts.FirstOrDefault() ?? "");
        }

        Set(kind, message);
    }

    public void Set(PhoenixMaintenanceKind kind, string? message)
    {
        message = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (message is { Length: > 500 }) message = message[..500];

        lock (_lock)
        {
            if (kind == Kind && message == Message) return;
            Kind    = kind;
            Message = kind == PhoenixMaintenanceKind.None ? null : message;
        }
        Changed?.Invoke();
    }
}
