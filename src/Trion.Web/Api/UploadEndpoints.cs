using Microsoft.AspNetCore.Http.Features;
using Trion.Core.Services.Uploads;

namespace Trion.Web.Api;

/// <summary>
/// Large uploads from the browser (<c>wwwroot/js/trion-upload.js</c>, the SDK's ZipUpload component): POST
/// /api/uploads starts one ({name, size} → {id}), PUT /api/uploads/{id}?offset= sends each piece of up to
/// 16 MB in order ({received}; 409 with what was received when the offset is not where the file is). Signed-in
/// users only (the fallback policy); the X-Trion-Upload header keeps other sites from sending (it needs a CORS
/// preflight they don't get).
/// </summary>
public static class UploadEndpoints
{
    private const string Header = "X-Trion-Upload";

    private sealed record StartRequest(string Name, long Size);

    public static IEndpointRouteBuilder MapUploadEndpoints(this IEndpointRouteBuilder app)
    {
        var uploads = app.MapGroup("/api/uploads")
            .AddEndpointFilter(async (inv, next) =>
                inv.HttpContext.Request.Headers[Header] == "1" ? await next(inv) : Results.NotFound());

        uploads.MapPost("", async (StartRequest req, UploadStore store, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(new { id = await store.CreateAsync(req.Name, req.Size, ct) });
            }
            catch (InvalidOperationException e)
            {
                return Results.Text(e.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        uploads.MapPut("/{id}", async (string id, long offset, HttpContext ctx, UploadStore store) =>
        {
            if (!UploadStore.IsId(id)) return Results.NotFound();
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = UploadStore.MaxPiece + 1024;
            try
            {
                var (accepted, received) = await store.AppendAsync(id, offset, ctx.Request.Body, ctx.RequestAborted);
                return Results.Json(new { received }, statusCode: accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
            }
            catch (InvalidOperationException e)
            {
                return Results.Text(e.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });
        return app;
    }
}
