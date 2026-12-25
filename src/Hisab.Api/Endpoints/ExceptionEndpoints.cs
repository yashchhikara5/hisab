using Hisab.Api.Auth;
using Hisab.Domain;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

public sealed record TransitionRequest(string Status, string? Note);
public sealed record CommentRequest(string Note);

/// The exceptions inbox: money at risk, sorted by rupees. Reads for any
/// member; lifecycle changes and comments for owner/finance.
public static class ExceptionEndpoints
{
    public static void MapExceptionEndpoints(this WebApplication app)
    {
        var ex = app.MapGroup("/api/workspaces/{workspaceId:guid}/exceptions")
            .WithTags("Exceptions").RequireAuthorization();

        ex.MapGet("/", async (Guid workspaceId, string? status, string? type,
            int? limit, int? offset, HttpContext http,
            IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (status is not null && !ExceptionLifecycle.TryParseStatus(status, out _))
                return Results.Problem("status must be open, investigating, resolved or written_off.",
                    statusCode: 400);
            if (type is not null && !ExceptionLifecycle.TryParseType(type, out _))
                return Results.Problem("Unknown exception type.", statusCode: 400);

            var pageSize = Math.Clamp(limit ?? 50, 1, 200);
            var pageOffset = Math.Max(0, offset ?? 0);
            var (items, total) = await store.ListAsync(
                workspaceId, status?.ToLowerInvariant(), type?.ToLowerInvariant(),
                pageSize, pageOffset, ct);
            return Results.Ok(new
            {
                total, limit = pageSize, offset = pageOffset,
                items = items.Select(ExceptionView.Of)
            });
        });

        ex.MapGet("/summary", async (Guid workspaceId, HttpContext http,
            IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var rows = await store.SummaryAsync(workspaceId, ct);
            var open = rows.Where(r => r.Status is "open" or "investigating").ToList();
            return Results.Ok(new
            {
                openCount = open.Sum(r => r.Count),
                openAmountPaise = open.Sum(r => r.AmountPaise),
                openAmountRupees = open.Sum(r => r.AmountPaise) / 100m,
                byStatusAndType = rows.Select(r => new
                {
                    r.Status, r.Type, r.Count, amountPaise = r.AmountPaise,
                    amountRupees = r.AmountPaise / 100m
                })
            });
        });

        ex.MapGet("/{exceptionId:guid}", async (Guid workspaceId, Guid exceptionId,
            HttpContext http, IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            var exception = await store.GetAsync(workspaceId, exceptionId, ct);
            if (exception is null) return Results.Problem("Exception not found.", statusCode: 404);
            var events = await store.ListEventsAsync(exceptionId, ct);
            return Results.Ok(new
            {
                exception = ExceptionView.Of(exception),
                events = events.Select(e => new { e.Id, e.Actor, e.Action, e.Note, e.CreatedAt })
            });
        });

        ex.MapPatch("/{exceptionId:guid}", async (Guid workspaceId, Guid exceptionId,
            TransitionRequest req, HttpContext http,
            IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (!ExceptionLifecycle.TryParseStatus(req.Status, out var to))
                return Results.Problem("status must be open, investigating, resolved or written_off.",
                    statusCode: 400);
            if (to == ExceptionStatus.WrittenOff && string.IsNullOrWhiteSpace(req.Note))
                return Results.Problem("Writing off money requires a note explaining why.",
                    statusCode: 400);

            var actor = await ActorEmailAsync(auth, http, ct);
            var (result, exception) = await store.TransitionAsync(
                workspaceId, exceptionId, to, req.Note, actor, ct);
            return result switch
            {
                TransitionResult.Done => Results.Ok(ExceptionView.Of(exception!)),
                TransitionResult.NotFound => Results.Problem("Exception not found.", statusCode: 404),
                _ => Results.Problem(
                    $"Cannot move an exception from '{exception!.Status}' to '{to.ToDbString()}'.",
                    statusCode: 409)
            };
        });

        ex.MapPost("/{exceptionId:guid}/comments", async (Guid workspaceId, Guid exceptionId,
            CommentRequest req, HttpContext http,
            IAuthStore auth, ExceptionStore store, CancellationToken ct) =>
        {
            var caller = await WorkspaceAccess.RequireWriterAsync(auth, workspaceId, http, ct);
            if (caller.Error is not null) return caller.Error;
            if (string.IsNullOrWhiteSpace(req.Note) || req.Note.Length > 2000)
                return Results.Problem("Comment must be 1-2000 characters.", statusCode: 400);

            var actor = await ActorEmailAsync(auth, http, ct);
            var added = await store.AddCommentAsync(workspaceId, exceptionId, req.Note, actor, ct);
            return added
                ? Results.Created($"/api/workspaces/{workspaceId}/exceptions/{exceptionId}",
                    new { actor, note = req.Note.Trim() })
                : Results.Problem("Exception not found.", statusCode: 404);
        });
    }

    private static async Task<string> ActorEmailAsync(
        IAuthStore auth, HttpContext http, CancellationToken ct)
    {
        var user = await auth.GetUserByIdAsync(CurrentUser.Id(http.User), ct);
        return user?.Email ?? "unknown";
    }
}

public static class ExceptionView
{
    public static object Of(ExceptionRecord e) => new
    {
        e.Id, e.Type, e.Status, e.RelatedRef, e.Detail,
        amountAtStakePaise = e.AmountAtStakePaise,
        amountAtStakeRupees = e.AmountAtStakePaise / 100m,
        e.FirstSeenAt,
        ageDays = Math.Max(0, (int)(DateTimeOffset.UtcNow - e.FirstSeenAt).TotalDays),
        e.ResolvedAt, e.ResolutionNote
    };
}
