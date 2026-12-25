using Dapper;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record MatchRow(
    Guid Id, string Rule, string CreatedBy, DateTimeOffset CreatedAt,
    string LeftType, string LeftRef, string RightType, string RightRef, long AmountPaise);

public enum ManualMatchResult { Done, PaymentNotFound, OrderNotFound, AlreadyMatched }

/// Manual match/unmatch + audit. Manual matches (created_by = actor
/// email) survive system recomputes; unmatching a system match records
/// an exclusion pair so the engine does not recreate it.
public sealed class MatchStore(string connectionString)
{
    static MatchStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    public async Task<IReadOnlyList<MatchRow>> ListAsync(
        Guid workspaceId, int limit, int offset, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<MatchRow>(new CommandDefinition("""
            SELECT m.id AS Id, m.rule AS Rule, m.created_by AS CreatedBy,
                   m.created_at AS CreatedAt,
                   li.item_type AS LeftType,
                   coalesce(p.gateway_payment_id, s.gateway_settlement_id, li.item_id::text) AS LeftRef,
                   ri.item_type AS RightType,
                   coalesce(o.external_order_id, bc.utr, ri.item_id::text) AS RightRef,
                   li.amount_paise AS AmountPaise
            FROM matches m
            JOIN match_items li ON li.match_id = m.id
                 AND li.item_type IN ('payment', 'settlement')
            JOIN match_items ri ON ri.match_id = m.id
                 AND ri.item_type IN ('order', 'bank_credit')
            LEFT JOIN payments p ON li.item_type = 'payment' AND p.id = li.item_id
            LEFT JOIN settlements s ON li.item_type = 'settlement' AND s.id = li.item_id
            LEFT JOIN orders o ON ri.item_type = 'order' AND o.id = ri.item_id
            LEFT JOIN bank_credits bc ON ri.item_type = 'bank_credit' AND bc.id = ri.item_id
            WHERE m.workspace_id = @workspaceId
            ORDER BY m.created_at DESC, m.id LIMIT @limit OFFSET @offset
            """, new { workspaceId, limit, offset }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<(ManualMatchResult Result, Guid? MatchId)> CreateManualMatchAsync(
        Guid workspaceId, string paymentRef, string orderRef, string? note, string actor,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var payment = await conn.QuerySingleOrDefaultAsync<PaymentLite>(new CommandDefinition("""
            SELECT id AS Id, (gross_paise - fee_paise - gst_on_fee_paise - tds_paise) AS NetPaise
            FROM payments WHERE workspace_id = @workspaceId AND gateway_payment_id = @paymentRef
            """, new { workspaceId, paymentRef }, tx, cancellationToken: ct));
        if (payment is null) { await tx.RollbackAsync(ct); return (ManualMatchResult.PaymentNotFound, null); }

        var orderId = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT id FROM orders
            WHERE workspace_id = @workspaceId AND external_order_id = @orderRef
            """, new { workspaceId, orderRef }, tx, cancellationToken: ct));
        if (orderId is null) { await tx.RollbackAsync(ct); return (ManualMatchResult.OrderNotFound, null); }

        var already = await conn.QuerySingleAsync<int>(new CommandDefinition("""
            SELECT count(*)::int FROM match_items mi
            JOIN matches m ON m.id = mi.match_id
            WHERE m.workspace_id = @workspaceId
              AND ((mi.item_type = 'payment' AND mi.item_id = @paymentId)
                OR (mi.item_type = 'order' AND mi.item_id = @orderId))
            """, new { workspaceId, paymentId = payment.Id, orderId }, tx, cancellationToken: ct));
        if (already > 0) { await tx.RollbackAsync(ct); return (ManualMatchResult.AlreadyMatched, null); }

        var matchId = await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
            INSERT INTO matches (workspace_id, rule, confidence, created_by)
            VALUES (@workspaceId, 'manual', 1, @actor) RETURNING id
            """, new { workspaceId, actor }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO match_items (match_id, item_type, item_id, amount_paise) VALUES
                (@matchId, 'payment', @paymentId, @NetPaise),
                (@matchId, 'order', @orderId, @NetPaise)
            """, new { matchId, paymentId = payment.Id, orderId, payment.NetPaise },
            tx, cancellationToken: ct));
        // A manual match settles open exceptions about this payment.
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO exception_events (exception_id, actor, action, note)
            SELECT id, @actor, 'resolved->manual_match', @note FROM exceptions
            WHERE workspace_id = @workspaceId AND related_ref = @paymentRef
              AND status IN ('open', 'investigating')
            """, new { workspaceId, paymentRef, actor, note }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE exceptions SET status = 'resolved', resolved_at = now(),
                resolution_note = coalesce(@note, 'Manually matched.')
            WHERE workspace_id = @workspaceId AND related_ref = @paymentRef
              AND status IN ('open', 'investigating')
            """, new { workspaceId, paymentRef, note }, tx, cancellationToken: ct));
        // Manual match overrides any earlier exclusion for the pair.
        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM manual_exclusions
            WHERE workspace_id = @workspaceId AND payment_ref = @paymentRef AND order_ref = @orderRef
            """, new { workspaceId, paymentRef, orderRef }, tx, cancellationToken: ct));
        await AuditAsync(conn, tx, workspaceId, "manual_match", actor,
            $"{paymentRef} -> {orderRef}" + (note is null ? "" : $": {note}"), ct);
        await tx.CommitAsync(ct);
        return (ManualMatchResult.Done, matchId);
    }

    private sealed record PaymentLite(Guid Id, long NetPaise);

    /// Unmatch: manual matches just delete; system matches delete plus an
    /// exclusion so recompute does not resurrect the pair.
    public async Task<bool> UnmatchAsync(
        Guid workspaceId, Guid matchId, string actor, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var match = await conn.QuerySingleOrDefaultAsync<MatchLite>(new CommandDefinition("""
            SELECT m.created_by AS CreatedBy,
                   p.gateway_payment_id AS PaymentRef, o.external_order_id AS OrderRef
            FROM matches m
            LEFT JOIN match_items pi ON pi.match_id = m.id AND pi.item_type = 'payment'
            LEFT JOIN payments p ON p.id = pi.item_id
            LEFT JOIN match_items oi ON oi.match_id = m.id AND oi.item_type = 'order'
            LEFT JOIN orders o ON o.id = oi.item_id
            WHERE m.workspace_id = @workspaceId AND m.id = @matchId
            """, new { workspaceId, matchId }, tx, cancellationToken: ct));
        if (match is null) { await tx.RollbackAsync(ct); return false; }

        if (match.CreatedBy == "system" && match.PaymentRef is not null && match.OrderRef is not null)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO manual_exclusions (workspace_id, payment_ref, order_ref, created_by)
                VALUES (@workspaceId, @PaymentRef, @OrderRef, @actor)
                ON CONFLICT (workspace_id, payment_ref, order_ref) DO NOTHING
                """, new { workspaceId, match.PaymentRef, match.OrderRef, actor },
                tx, cancellationToken: ct));
        }
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM match_items WHERE match_id = @matchId",
            new { matchId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM matches WHERE id = @matchId", new { matchId }, tx, cancellationToken: ct));
        await AuditAsync(conn, tx, workspaceId, "unmatch", actor,
            $"{match.PaymentRef} -> {match.OrderRef} (was {match.CreatedBy})", ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private sealed record MatchLite(string CreatedBy, string? PaymentRef, string? OrderRef);

    private static async Task AuditAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workspaceId,
        string action, string actor, string detail, CancellationToken ct) =>
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO match_events (workspace_id, action, actor, detail)
            VALUES (@workspaceId, @action, @actor, @detail)
            """, new { workspaceId, action, actor, detail }, tx, cancellationToken: ct));

    // --- recompute guards, used by the worker ---

    public async Task<(HashSet<string> PaymentRefs, HashSet<string> OrderRefs,
        HashSet<(string, string)> Exclusions)> LoadManualOverridesAsync(
        Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var payments = await conn.QueryAsync<string>(new CommandDefinition("""
            SELECT p.gateway_payment_id FROM match_items mi
            JOIN matches m ON m.id = mi.match_id AND m.created_by <> 'system'
            JOIN payments p ON p.id = mi.item_id
            WHERE m.workspace_id = @workspaceId AND mi.item_type = 'payment'
            """, new { workspaceId }, cancellationToken: ct));
        var orders = await conn.QueryAsync<string>(new CommandDefinition("""
            SELECT o.external_order_id FROM match_items mi
            JOIN matches m ON m.id = mi.match_id AND m.created_by <> 'system'
            JOIN orders o ON o.id = mi.item_id
            WHERE m.workspace_id = @workspaceId AND mi.item_type = 'order'
            """, new { workspaceId }, cancellationToken: ct));
        var exclusions = await conn.QueryAsync<ExclusionRow>(new CommandDefinition("""
            SELECT payment_ref AS PaymentRef, order_ref AS OrderRef
            FROM manual_exclusions WHERE workspace_id = @workspaceId
            """, new { workspaceId }, cancellationToken: ct));
        return (payments.ToHashSet(), orders.ToHashSet(),
            exclusions.Select(e => (e.PaymentRef, e.OrderRef)).ToHashSet());
    }

    private sealed record ExclusionRow(string PaymentRef, string OrderRef);
}
