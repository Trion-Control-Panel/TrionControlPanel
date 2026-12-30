using System.Net;
using System.Text.Json;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Orchestration;
using Trion.Web.Services.Window;

namespace Trion.Web.Api;

/// <summary>
/// What the Trion window (Trion.exe on Windows: tray icon, Windows notifications) needs while
/// nobody is signed in. All of it answers only on this machine (loopback). Linking needs a
/// signed-in user; everything else the window key from linking (header X-Trion-Window-Key),
/// checked against <see cref="WindowLinkStore"/>.
/// </summary>
public static class WindowEndpoints
{
    public const string KeyHeader = "X-Trion-Window-Key";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWindowEndpoints(this IEndpointRouteBuilder app)
    {
        // The page inside the window asks for a key once someone signed in (cookie): the custom
        // header keeps other sites from triggering it (it needs a CORS preflight they don't get)
        app.MapPost("/api/window/link", async (HttpContext ctx, WindowLinkStore links) =>
        {
            if (!IsLocal(ctx) || ctx.Request.Headers["X-Trion-Window"] != "1") return Results.NotFound();
            var label = $"{Environment.MachineName} ({ctx.User.Identity?.Name ?? "?"})";
            return Results.Json(new { key = await links.IssueAsync(label, ctx.RequestAborted) }, Json);
        });

        var window = app.MapGroup("/api/window")
            .AllowAnonymous()                                     // the window key below instead
            .AddEndpointFilter(async (inv, next) =>
            {
                var ctx   = inv.HttpContext;
                var links = ctx.RequestServices.GetRequiredService<WindowLinkStore>();
                if (!IsLocal(ctx)) return Results.NotFound();
                if (await links.FindAsync(ctx.Request.Headers[KeyHeader], ctx.RequestAborted) is not { } link)
                    return Results.Unauthorized();
                await links.TouchAsync(link.Id, ctx.RequestAborted);
                return await next(inv);
            });

        // Server-sent events: one "data: {title, body, url, tag}" per notification, a comment
        // every 25 s so the window notices a dead connection
        window.MapGet("/events", async (HttpContext ctx, WindowNotificationHub hub, IHostApplicationLifetime life) =>
        {
            // Ends with the request and when Trion stops: an open stream made every stop of the service
            // wait its full 30 s and then end as a crash
            using var open = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, life.ApplicationStopping);
            var ended = open.Token;
            ctx.Response.Headers.ContentType  = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-store";
            using var sub = hub.Subscribe();
            await ctx.Response.WriteAsync(": connected\n\n", ended);
            await ctx.Response.Body.FlushAsync(ended);
            while (!ended.IsCancellationRequested)
            {
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(ended);
                beat.CancelAfter(TimeSpan.FromSeconds(25));
                string line;
                try
                {
                    var n = await sub.Reader.ReadAsync(beat.Token);
                    line = $"data: {JsonSerializer.Serialize(n, Json)}\n\n";
                }
                catch (OperationCanceledException) when (!ended.IsCancellationRequested)
                {
                    line = ": ping\n\n";
                }
                catch (OperationCanceledException) { break; }
                await ctx.Response.WriteAsync(line, ended);
                await ctx.Response.Body.FlushAsync(ended);
            }
        });

        // For the tray menu: the two services and every game server, in the panel's words
        window.MapGet("/status", async (HttpContext ctx, IInfrastructureServices infra, IServerOrchestrator orchestrator) =>
        {
            var services = infra.GetStatuses().Where(s => s.IsManaged).Select(s =>
            {
                var d = s.Describe();
                return new { name = s.DisplayName, state = d.State.ToString(), text = d.Text };
            });
            var servers = (await orchestrator.GetServersAsync(ctx.RequestAborted)).Select(s =>
            {
                var d = s.Describe();
                return new { name = s.Title, state = d.State.ToString(), text = d.Text, active = s.IsActive };
            });
            return Results.Json(new { services, servers }, Json);
        });

        // The tray's Start all / Stop all: the database first on start, last on stop
        window.MapPost("/servers/start-all", async (HttpContext ctx, IInfrastructureServices infra, IServerOrchestrator orchestrator) =>
        {
            var errors = new List<string>();
            await orchestrator.StartAllAsync(infra, (what, e) => errors.Add($"{what}: {e.Message}"), ctx.RequestAborted);
            return Results.Json(new { errors }, Json);
        });
        window.MapPost("/servers/stop-all", async (HttpContext ctx, IInfrastructureServices infra, IServerOrchestrator orchestrator) =>
        {
            var errors = new List<string>();
            await orchestrator.StopAllAsync(infra, (what, e) => errors.Add($"{what}: {e.Message}"), ctx.RequestAborted);
            return Results.Json(new { errors }, Json);
        });

        return app;
    }

    private static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
}
