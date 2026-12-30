using Microsoft.AspNetCore.Http.HttpResults;
using Trion.Core.Abstractions.Services;
using Trion.Core.Services.Orchestration;

namespace Trion.Web.Api;

public static class ServerControlEndpoints
{
    public static IEndpointRouteBuilder MapServerControlEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/server")
            .WithTags("Server Control")
            .RequireAuthorization("RequireGmLevel2")
            // A change needs an API token or this header: another site's page can send neither
            // (a header needs a CORS preflight it does not get), so the sign-in cookie alone is not enough.
            .AddEndpointFilter(async (inv, next) =>
            {
                var req = inv.HttpContext.Request;
                var changes = !HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method);
                var ok = !changes
                    || req.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    || req.Headers["X-Trion-Api"] == "1";
                return ok ? await next(inv) : Results.StatusCode(StatusCodes.Status403Forbidden);
            });

        // POST /api/server/{id}/start  -- the server is one Trion knows by this id; no path is taken from the caller
        group.MapPost("/{id}/start", StartServer)
            .WithName("StartServer")
            .WithSummary("Starts a server by its id.");

        // POST /api/server/{id}/stop
        group.MapPost("/{id}/stop", StopServer)
            .WithName("StopServer")
            .WithSummary("Stops a running server profile.");

        // POST /api/server/{id}/restart
        group.MapPost("/{id}/restart", RestartServer)
            .WithName("RestartServer")
            .WithSummary("Restarts a server profile (uses the last known EmulatorProfile).");

        // GET /api/server/{id}/status
        group.MapGet("/{id}/status", GetStatus)
            .WithName("GetServerStatus")
            .WithSummary("Returns the orchestrator status for a specific profile.")
            .Produces<OrchestratorStatus>(StatusCodes.Status200OK);

        // GET /api/server/statuses
        group.MapGet("/statuses", GetAllStatuses)
            .WithName("GetAllServerStatuses")
            .WithSummary("Returns orchestrator statuses for all registered profiles.")
            .Produces<IReadOnlyList<OrchestratorStatus>>(StatusCodes.Status200OK);

        return app;
    }

    private static async Task<Results<Ok, NotFound>> StartServer(
        string id,
        ServerProfileRegistry registry,
        IEmulatorOrchestrator orchestrator,
        CancellationToken ct)
    {
        // Only what the host itself installed or registered: the program's path never comes from the request
        if (await registry.FindAsync(id, ct) is not { } server) return TypedResults.NotFound();
        await orchestrator.StartAsync(server.Profile, ct);
        return TypedResults.Ok();
    }

    private static async Task<Ok> StopServer(
        string id,
        IEmulatorOrchestrator orchestrator,
        CancellationToken ct)
    {
        await orchestrator.StopAsync(id, ct);
        return TypedResults.Ok();
    }

    private static async Task<Ok> RestartServer(
        string id,
        IEmulatorOrchestrator orchestrator,
        CancellationToken ct)
    {
        await orchestrator.RestartAsync(id, ct);
        return TypedResults.Ok();
    }

    private static async Task<Ok<OrchestratorStatus>> GetStatus(
        string id,
        IEmulatorOrchestrator orchestrator)
    {
        var status = await orchestrator.GetStatusAsync(id);
        return TypedResults.Ok(status);
    }

    private static Ok<IReadOnlyList<OrchestratorStatus>> GetAllStatuses(
        IEmulatorOrchestrator orchestrator) =>
        TypedResults.Ok(orchestrator.GetAllStatuses());
}
