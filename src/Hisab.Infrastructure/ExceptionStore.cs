using Dapper;
using Hisab.Domain;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record ExceptionRecord(
    Guid Id, string Type, long AmountAtStakePaise, string Status,
    string? RelatedRef, string? Detail, DateTimeOffset FirstSeenAt,
    DateTimeOffset? ResolvedAt, string? ResolutionNote);

public sealed record ExceptionEventRecord(
    Guid Id, string Actor, string Action, string? Note, DateTimeOffset CreatedAt);

public sealed record ExceptionSummaryRow(string Status, string Type, int Count, long AmountPaise);

public enum TransitionResult { Done, NotFound, InvalidTransition }

/// Exceptions inbox persistence. The inbox is money at risk, sorted by
/// rupees: largest amount first, oldest first within an amount.
public sealed class ExceptionStore(string connectionString)
{
    static ExceptionStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    private const string Select = """
        SELECT id AS Id, type AS Type, amount_at_stake_paise AS AmountAtStakePaise,
               status AS Status, related_ref AS RelatedRef, detail AS Detail,
               first_seen_at AS FirstSeenAt, resolved_at AS ResolvedAt,
               resolution_note AS ResolutionNote
        FROM exceptions
        """;

    public async Task<(IReadOnlyList<ExceptionRecord> Items, int Total)> ListAsync(
        Guid workspaceId, string? status, string? type, int limit, int offset,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        const string where = """
             WHERE workspace_id = @workspaceId
               AND (@status IS NULL OR status = @status)
               AND (@type IS NULL OR type = @type)
            """;
        var total = await conn.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT count(*)::int FROM exceptions" + where,
            new { workspaceId, status, type }, cancellationToken: ct));
        var items = await conn.QueryAsync<ExceptionRecord>(new CommandDefinition(
            Select + where + """
             ORDER BY amount_at_stake_paise DESC, first_seen_at ASC
             LIMIT @limit OFFSET @offset
             """,
            new { workspaceId, status, type, limit, offset }, cancellationToken: ct));
        return (items.AsList(), total);
    }

    public async Task<IReadOnlyList<ExceptionSummaryRow>> SummaryAsync(
        Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<ExceptionSummaryRow>(new CommandDefinition("""
            SELECT status AS Status, type AS Type, count(*)::int AS Count,
                   coalesce(sum(amount_at_stake_paise), 0)::bigint AS AmountPaise
            FROM exceptions WHERE workspace_id = @workspaceId
            GROUP BY status, type ORDER BY status, type
            """, new { workspaceId }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<ExceptionRecord?> GetAsync(
        Guid workspaceId, Guid exceptionId, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleOrDefaultAsync<ExceptionRecord>(new CommandDefinition(
            Select + " WHERE workspace_id = @workspaceId AND id = @exceptionId",
            new { workspaceId, exceptionId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ExceptionEventRecord>> ListEventsAsync(
        Guid exceptionId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<ExceptionEventRecord>(new CommandDefinition("""
            SELECT id AS Id, actor AS Actor, action AS Action, note AS Note,
                   created_at AS CreatedAt
            FROM exception_events WHERE exception_id = @exceptionId
            ORDER BY created_at ASC
            """, new { exceptionId }, cancellationToken: ct));
        return rows.AsList();
    }

    /// Lifecycle transition with audit event, in one transaction. The row is
    /// locked FOR UPDATE so concurrent transitions cannot interleave.
    public async Task<(TransitionResult Result, ExceptionRecord? Exception)> TransitionAsync(
        Guid workspaceId, Guid exceptionId, ExceptionStatus to, string? note,
        string actor, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var current = await conn.QuerySingleOrDefaultAsync<ExceptionRecord>(new CommandDefinition(
            Select + " WHERE workspace_id = @workspaceId AND id = @exceptionId FOR UPDATE",
            new { workspaceId, exceptionId }, tx, cancellationToken: ct));
        if (current is null)
        {
            await tx.RollbackAsync(ct);
            return (TransitionResult.NotFound, null);
        }

        ExceptionLifecycle.TryParseStatus(current.Status, out var from);
        if (!ExceptionLifecycle.CanTransition(from, to))
        {
            await tx.RollbackAsync(ct);
            return (TransitionResult.InvalidTransition, current);
        }

        var updated = await conn.QuerySingleAsync<ExceptionRecord>(new CommandDefinition("""
            UPDATE exceptions SET
                status = @status,
                resolved_at = CASE WHEN @terminal THEN now() ELSE NULL END,
                resolution_note = CASE WHEN @terminal THEN @note ELSE NULL END
            WHERE id = @exceptionId
            RETURNING id AS Id, type AS Type, amount_at_stake_paise AS AmountAtStakePaise,
                      status AS Status, related_ref AS RelatedRef, detail AS Detail,
                      first_seen_at AS FirstSeenAt, resolved_at AS ResolvedAt,
                      resolution_note AS ResolutionNote
            """,
            new
            {
                exceptionId, status = to.ToDbString(), terminal = to.IsTerminal(),
                note = string.IsNullOrWhiteSpace(note) ? null : note.Trim()
            }, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO exception_events (exception_id, actor, action, note)
            VALUES (@exceptionId, @actor, @action, @note)
            """,
            new
            {
                exceptionId, actor, action = $"{from.ToDbString()}->{to.ToDbString()}",
                note = string.IsNullOrWhiteSpace(note) ? null : note.Trim()
            }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return (TransitionResult.Done, updated);
    }

    public async Task<bool> AddCommentAsync(
        Guid workspaceId, Guid exceptionId, string note, string actor,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO exception_events (exception_id, actor, action, note)
            SELECT id, @actor, 'comment', @note FROM exceptions
            WHERE workspace_id = @workspaceId AND id = @exceptionId
            """, new { workspaceId, exceptionId, actor, note = note.Trim() },
            cancellationToken: ct));
        return rows == 1;
    }
}
