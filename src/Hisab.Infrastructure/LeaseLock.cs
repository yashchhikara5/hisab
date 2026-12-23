using Dapper;
using Npgsql;

namespace Hisab.Infrastructure;

/// Lease-based lock for effectively-once file processing (ADR 0003).
/// Insert-based acquire, heartbeat renewal, conditional takeover of stale
/// leases, instance-scoped release. Backed by PostgreSQL.
public interface ILeaseLock
{
    Task<bool> TryAcquireAsync(string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default);
    Task<bool> HeartbeatAsync(string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default);
    Task ReleaseAsync(string key, string ownerInstance, CancellationToken ct = default);
}

public sealed class PostgresLeaseLock(string connectionString) : ILeaseLock
{
    private NpgsqlConnection Open() => new(connectionString);

    /// Acquire succeeds only if no lease exists or the existing lease has
    /// expired (its owner died or stopped heartbeating). The conditional
    /// UPDATE makes takeover atomic — two contenders cannot both win.
    public async Task<bool> TryAcquireAsync(
        string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default)
    {
        await using var conn = Open();
        var acquired = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            INSERT INTO lease_locks (lock_key, owner_instance, acquired_at, expires_at)
            VALUES (@key, @ownerInstance, now(), now() + make_interval(secs => @leaseSeconds))
            ON CONFLICT (lock_key) DO UPDATE
                SET owner_instance = EXCLUDED.owner_instance,
                    acquired_at = now(),
                    expires_at = EXCLUDED.expires_at
                WHERE lease_locks.expires_at < now()
            RETURNING lock_key
            """,
            new { key, ownerInstance, leaseSeconds = lease.TotalSeconds },
            cancellationToken: ct));
        return acquired is not null;
    }

    /// Renew only our own, still-live lease. False means we lost it
    /// (expired and possibly taken over) and must stop work.
    public async Task<bool> HeartbeatAsync(
        string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE lease_locks
            SET expires_at = now() + make_interval(secs => @leaseSeconds)
            WHERE lock_key = @key AND owner_instance = @ownerInstance AND expires_at > now()
            """,
            new { key, ownerInstance, leaseSeconds = lease.TotalSeconds },
            cancellationToken: ct));
        return rows == 1;
    }

    /// Instance-scoped: a worker can never release another worker's lease.
    public async Task ReleaseAsync(string key, string ownerInstance, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM lease_locks WHERE lock_key = @key AND owner_instance = @ownerInstance
            """, new { key, ownerInstance }, cancellationToken: ct));
    }
}
