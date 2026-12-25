using System.Text.Json;
using Hisab.Api.Auth;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

/// Alert delivery ledger + DLQ replay. Dead deliveries stay visible
/// here until a human replays them — nothing silently dropped.
public static class AlertEndpoints
{
    public static void MapAlertEndpoints(this WebApplication app)
    {
        var alerts = app.MapGroup("/api/workspaces/{workspaceId:guid}/alerts")
            .WithTags("Alerts").RequireAuthorization();

        alerts.MapGet("/", async (Guid workspaceId, int? limit, HttpContext http,
            IAuthStore auth, AlertStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var rows = await store.ListAsync(workspaceId, Math.Clamp(limit ?? 50, 1, 200), ct);
            return Results.Ok(new
            {
                items = rows.Select(r => new
                {
                    deliveryId = r.DeliveryId, outboxEventId = r.OutboxEventId,
                    r.Type, r.Channel, r.Status, r.Attempts, r.LastError,
                    r.NextAttemptAt, r.DeliveredAt, r.CreatedAt,
                    payload = JsonDocument.Parse(r.Payload).RootElement
                })
            });
        });

        alerts.MapPost("/{deliveryId:guid}/replay", async (Guid workspaceId, Guid deliveryId,
            HttpContext http, IAuthStore auth, AlertStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var replayed = await store.ReplayAsync(workspaceId, deliveryId, ct);
            return replayed
                ? Results.Ok(new { deliveryId, status = "pending" })
                : Results.Problem("Delivery not found or not replayable.", statusCode: 404);
        });
    }
}
