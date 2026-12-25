using Dapper;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record AlertDeliveryRow(
    Guid DeliveryId, Guid OutboxEventId, string Type, string Payload,
    string Channel, string Status, int Attempts, string? LastError,
    DateTimeOffset? NextAttemptAt, DateTimeOffset? DeliveredAt, DateTimeOffset CreatedAt);

public sealed record DueDelivery(
    Guid DeliveryId, Guid OutboxEventId, string Payload, int Attempts);

/// Alert delivery ledger + DLQ. An outbox event is dispatched when its
/// delivery succeeds; failures retry with backoff and dead-letter after
/// max attempts, where a human can replay them from the API.
public sealed class AlertStore(string connectionString)
{
    static AlertStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    /// Create pending webhook deliveries for undispatched alert events.
    public async Task<int> EnqueueDueDeliveriesAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO alert_deliveries (outbox_event_id, channel, status, next_attempt_at)
            SELECT id, 'webhook', 'pending', now() FROM outbox_events
            WHERE type = 'exception.detected' AND dispatched_at IS NULL
            ON CONFLICT (outbox_event_id, channel) DO NOTHING
            """, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<DueDelivery>> ClaimDueAsync(
        int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<DueDelivery>(new CommandDefinition("""
            SELECT d.id AS DeliveryId, d.outbox_event_id AS OutboxEventId,
                   e.payload::text AS Payload, d.attempts AS Attempts
            FROM alert_deliveries d
            JOIN outbox_events e ON e.id = d.outbox_event_id
            WHERE d.status = 'pending'
              AND (d.next_attempt_at IS NULL OR d.next_attempt_at <= now())
            ORDER BY d.created_at LIMIT @limit
            """, new { limit }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task MarkDeliveredAsync(Guid deliveryId, Guid eventId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE alert_deliveries
            SET status = 'delivered', attempts = attempts + 1,
                delivered_at = now(), last_error = NULL
            WHERE id = @deliveryId
            """, new { deliveryId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE outbox_events SET dispatched_at = now() WHERE id = @eventId",
            new { eventId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task MarkFailedAsync(
        Guid deliveryId, string error, int maxAttempts, TimeSpan backoff,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE alert_deliveries SET
                attempts = attempts + 1,
                last_error = @error,
                status = CASE WHEN attempts + 1 >= @maxAttempts THEN 'dead' ELSE 'pending' END,
                next_attempt_at = now() + @backoffSeconds * interval '1 second'
            WHERE id = @deliveryId
            """,
            new { deliveryId, error, maxAttempts, backoffSeconds = backoff.TotalSeconds },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AlertDeliveryRow>> ListAsync(
        Guid workspaceId, int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<AlertDeliveryRow>(new CommandDefinition("""
            SELECT d.id AS DeliveryId, d.outbox_event_id AS OutboxEventId, e.type AS Type,
                   e.payload::text AS Payload, d.channel AS Channel, d.status AS Status,
                   d.attempts AS Attempts, d.last_error AS LastError,
                   d.next_attempt_at AS NextAttemptAt, d.delivered_at AS DeliveredAt,
                   d.created_at AS CreatedAt
            FROM alert_deliveries d
            JOIN outbox_events e ON e.id = d.outbox_event_id
            WHERE e.workspace_id = @workspaceId
            ORDER BY d.created_at DESC LIMIT @limit
            """, new { workspaceId, limit }, cancellationToken: ct));
        return rows.AsList();
    }

    /// DLQ replay: dead/failed delivery back to pending, attempts reset.
    public async Task<bool> ReplayAsync(
        Guid workspaceId, Guid deliveryId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE alert_deliveries d
            SET status = 'pending', attempts = 0, next_attempt_at = now(), last_error = NULL
            FROM outbox_events e
            WHERE d.id = @deliveryId AND e.id = d.outbox_event_id
              AND e.workspace_id = @workspaceId AND d.status IN ('dead', 'pending')
            """, new { workspaceId, deliveryId }, cancellationToken: ct));
        return rows == 1;
    }
}
