using Dapper;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record DashboardData(
    int OrderCount, long OrderValuePaise,
    int CapturedPaymentCount, long GrossPaise, long FeePaise, long GstPaise, long TdsPaise,
    int MatchedPaymentCount, long MatchedValuePaise,
    int SettlementCount, int SettledCount, long SettledAmountPaise, long ExpectedAmountPaise,
    int BankCreditCount, long BankCreditAmountPaise,
    int OpenExceptionCount, long OpenExceptionAmountPaise, DateTimeOffset? OldestOpenExceptionAt,
    int ProcessedFileCount);

/// One-shot aggregates for the dashboard. All sums cast to bigint —
/// Postgres sum(bigint) returns numeric, which Dapper sees as decimal.
public sealed class DashboardStore(string connectionString)
{
    static DashboardStore() => DapperSetup.Ensure();

    public async Task<DashboardData> GetAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        return await conn.QuerySingleAsync<DashboardData>(new CommandDefinition("""
            SELECT
              (SELECT count(*)::int FROM orders WHERE workspace_id = @workspaceId) AS OrderCount,
              (SELECT coalesce(sum(amount_paise),0)::bigint FROM orders
                WHERE workspace_id = @workspaceId) AS OrderValuePaise,
              (SELECT count(*)::int FROM payments
                WHERE workspace_id = @workspaceId AND status = 'captured') AS CapturedPaymentCount,
              (SELECT coalesce(sum(gross_paise),0)::bigint FROM payments
                WHERE workspace_id = @workspaceId AND status = 'captured') AS GrossPaise,
              (SELECT coalesce(sum(fee_paise),0)::bigint FROM payments
                WHERE workspace_id = @workspaceId AND status = 'captured') AS FeePaise,
              (SELECT coalesce(sum(gst_on_fee_paise),0)::bigint FROM payments
                WHERE workspace_id = @workspaceId AND status = 'captured') AS GstPaise,
              (SELECT coalesce(sum(tds_paise),0)::bigint FROM payments
                WHERE workspace_id = @workspaceId AND status = 'captured') AS TdsPaise,
              (SELECT count(*)::int FROM match_items mi
                JOIN matches m ON m.id = mi.match_id
                WHERE m.workspace_id = @workspaceId AND mi.item_type = 'payment')
                AS MatchedPaymentCount,
              (SELECT coalesce(sum(mi.amount_paise),0)::bigint FROM match_items mi
                JOIN matches m ON m.id = mi.match_id
                WHERE m.workspace_id = @workspaceId AND mi.item_type = 'payment')
                AS MatchedValuePaise,
              (SELECT count(*)::int FROM settlements WHERE workspace_id = @workspaceId)
                AS SettlementCount,
              (SELECT count(*)::int FROM settlements
                WHERE workspace_id = @workspaceId AND status = 'settled') AS SettledCount,
              (SELECT coalesce(sum(amount_paise),0)::bigint FROM settlements
                WHERE workspace_id = @workspaceId AND status = 'settled') AS SettledAmountPaise,
              (SELECT coalesce(sum(amount_paise),0)::bigint FROM settlements
                WHERE workspace_id = @workspaceId AND status = 'expected') AS ExpectedAmountPaise,
              (SELECT count(*)::int FROM bank_credits WHERE workspace_id = @workspaceId)
                AS BankCreditCount,
              (SELECT coalesce(sum(amount_paise),0)::bigint FROM bank_credits
                WHERE workspace_id = @workspaceId) AS BankCreditAmountPaise,
              (SELECT count(*)::int FROM exceptions
                WHERE workspace_id = @workspaceId AND status IN ('open','investigating'))
                AS OpenExceptionCount,
              (SELECT coalesce(sum(amount_at_stake_paise),0)::bigint FROM exceptions
                WHERE workspace_id = @workspaceId AND status IN ('open','investigating'))
                AS OpenExceptionAmountPaise,
              (SELECT min(first_seen_at) FROM exceptions
                WHERE workspace_id = @workspaceId AND status IN ('open','investigating'))
                AS OldestOpenExceptionAt,
              (SELECT count(*)::int FROM source_files
                WHERE workspace_id = @workspaceId AND status = 'processed') AS ProcessedFileCount
            """, new { workspaceId }, cancellationToken: ct));
    }
}
