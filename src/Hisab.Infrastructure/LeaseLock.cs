namespace Hisab.Infrastructure;

/// Lease-based lock for effectively-once file processing (ADR 0003).
/// Insert-based acquire, heartbeat renewal, conditional takeover of stale
/// leases, instance-scoped release. Backed by PostgreSQL in production.
public interface ILeaseLock
{
    Task<bool> TryAcquireAsync(string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default);
    Task<bool> HeartbeatAsync(string key, string ownerInstance, TimeSpan lease, CancellationToken ct = default);
    Task ReleaseAsync(string key, string ownerInstance, CancellationToken ct = default);
}
