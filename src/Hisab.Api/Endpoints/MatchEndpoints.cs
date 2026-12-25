using System.Text;
using Hisab.Api.Auth;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

public sealed record ManualMatchRequest(string PaymentRef, string OrderRef, string? Note);

/// Manual match/unmatch with audit, plus CSV exports for finance.
public static class MatchEndpoints
{
    public static void MapMatchEndpoints(this WebApplication app)
    {
        var matches = app.MapGroup("/api/workspaces/{workspaceId:guid}/matches")
            .WithTags("Matches").RequireAuthorization();

        matches.MapGet("/", async (Guid workspaceId, int? limit, int? offset,
            HttpContext http, IAuthStore auth, MatchStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var rows = await store.ListAsync(
                workspaceId, Math.Clamp(limit ?? 50, 1, 500), Math.Max(0, offset ?? 0), ct);
            return Results.Ok(new
            {
                items = rows.Select(r => new
                {
                    r.Id, r.Rule, r.CreatedBy, r.CreatedAt,
                    left = new { type = r.LeftType, @ref = r.LeftRef },
                    right = new { type = r.RightType, @ref = r.RightRef },
                    amountPaise = r.AmountPaise, amountRupees = r.AmountPaise / 100m
                })
            });
        });

        matches.MapPost("/", async (Guid workspaceId, ManualMatchRequest req,
            HttpContext http, IAuthStore auth, MatchStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (string.IsNullOrWhiteSpace(req.PaymentRef) || string.IsNullOrWhiteSpace(req.OrderRef))
                return Results.Problem("paymentRef and orderRef are required.", statusCode: 400);
            var actor = await ActorEmailAsync(auth, http, ct);
            var (result, matchId) = await store.CreateManualMatchAsync(
                workspaceId, req.PaymentRef.Trim(), req.OrderRef.Trim(), req.Note, actor, ct);
            return result switch
            {
                ManualMatchResult.Done => Results.Created(
                    $"/api/workspaces/{workspaceId}/matches/{matchId}",
                    new { id = matchId, rule = "manual", createdBy = actor }),
                ManualMatchResult.PaymentNotFound =>
                    Results.Problem("Payment not found.", statusCode: 404),
                ManualMatchResult.OrderNotFound =>
                    Results.Problem("Order not found.", statusCode: 404),
                _ => Results.Problem(
                    "Payment or order is already matched; unmatch it first.", statusCode: 409)
            };
        });

        matches.MapDelete("/{matchId:guid}", async (Guid workspaceId, Guid matchId,
            HttpContext http, IAuthStore auth, MatchStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var actor = await ActorEmailAsync(auth, http, ct);
            var done = await store.UnmatchAsync(workspaceId, matchId, actor, ct);
            return done ? Results.NoContent()
                : Results.Problem("Match not found.", statusCode: 404);
        });

        var export = app.MapGroup("/api/workspaces/{workspaceId:guid}/export")
            .WithTags("Export").RequireAuthorization();

        export.MapGet("/exceptions.csv", async (Guid workspaceId, HttpContext http,
            IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var (items, _) = await store.ListAsync(workspaceId, null, null, 100_000, 0, ct);
            var csv = new StringBuilder(
                "type,status,related_ref,amount_at_stake_paise,amount_at_stake_rupees,first_seen_at,resolved_at,resolution_note,detail\n");
            foreach (var e in items)
                csv.AppendLine(string.Join(",", new[]
                {
                    e.Type, e.Status, e.RelatedRef ?? "", e.AmountAtStakePaise.ToString(),
                    (e.AmountAtStakePaise / 100m).ToString("0.00"),
                    e.FirstSeenAt.ToString("o"), e.ResolvedAt?.ToString("o") ?? "",
                    Csv(e.ResolutionNote), Csv(e.Detail)
                }));
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()),
                "text/csv", "hisab-exceptions.csv");
        });

        export.MapGet("/matches.csv", async (Guid workspaceId, HttpContext http,
            IAuthStore auth, MatchStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var rows = await store.ListAsync(workspaceId, 100_000, 0, ct);
            var csv = new StringBuilder(
                "rule,created_by,left_type,left_ref,right_type,right_ref,amount_paise,amount_rupees,created_at\n");
            foreach (var r in rows)
                csv.AppendLine(string.Join(",", new[]
                {
                    r.Rule, r.CreatedBy, r.LeftType, r.LeftRef, r.RightType, r.RightRef,
                    r.AmountPaise.ToString(), (r.AmountPaise / 100m).ToString("0.00"),
                    r.CreatedAt.ToString("o")
                }));
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()),
                "text/csv", "hisab-matches.csv");
        });
    }

    private static string Csv(string? value) =>
        value is null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";

    private static async Task<string> ActorEmailAsync(
        IAuthStore auth, HttpContext http, CancellationToken ct)
    {
        var user = await auth.GetUserByIdAsync(CurrentUser.Id(http.User), ct);
        return user?.Email ?? "unknown";
    }
}
