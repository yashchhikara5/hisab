using System.Text.Json;
using Dapper;
using Hisab.Domain;
using Npgsql;

namespace Hisab.Infrastructure;

public sealed record OrderRow(Guid Id, Order Order);
public sealed record PaymentRow(Guid Id, Payment Payment);
public sealed record BankCreditRow(Guid Id, BankCredit Credit);
public sealed record SettlementSync(string Gateway, string SettlementId, long AmountPaise,
    DateOnly ExpectedDate, IReadOnlyList<(Guid PaymentId, long NetPaise)> Lines);
public sealed record SettlementBankMatchRow(Guid SettlementId, Guid CreditId,
    long AmountPaise, string? Utr, DateTimeOffset CreditedAt);

/// Worker-side persistence: claiming files, idempotent upserts of parsed
/// rows, and recomputing matches/exceptions. Every write is safe to replay —
/// a worker killed mid-file can be retried without double-counting.
public sealed class ProcessingStore(string connectionString)
{
    static ProcessingStore() => DapperSetup.Ensure();

    private NpgsqlConnection Open() => new(connectionString);

    private const string FileSelect = """
        SELECT id AS Id, workspace_id AS WorkspaceId, source_type AS SourceType,
               gateway AS Gateway, original_filename AS OriginalFilename,
               storage_key AS StorageKey, sha256 AS Sha256, size_bytes AS SizeBytes,
               row_count AS RowCount, status AS Status, created_at AS CreatedAt
        FROM source_files
        """;

    /// Uploaded files, plus files stuck in 'processing' whose lease has long
    /// expired (worker died) — those are reclaimed and reprocessed.
    public async Task<IReadOnlyList<SourceFileRecord>> GetClaimableFilesAsync(
        int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<SourceFileRecord>(new CommandDefinition(
            FileSelect + """
              WHERE status = 'uploaded'
                OR (status = 'processing' AND processing_started_at < now() - interval '10 minutes')
             ORDER BY created_at LIMIT @limit
             """, new { limit }, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<bool> TryMarkProcessingAsync(Guid fileId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE source_files SET status = 'processing', processing_started_at = now()
            WHERE id = @fileId
              AND (status = 'uploaded'
                   OR (status = 'processing' AND processing_started_at < now() - interval '10 minutes'))
            """, new { fileId }, cancellationToken: ct));
        return rows == 1;
    }

    public async Task<Guid> StartJobAsync(Guid fileId, CancellationToken ct = default)
    {
        await using var conn = Open();
        return await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
            INSERT INTO processing_jobs (source_file_id) VALUES (@fileId) RETURNING id
            """, new { fileId }, cancellationToken: ct));
    }

    public async Task FinishJobAsync(Guid jobId, Guid fileId, bool succeeded, int rowsProcessed,
        IReadOnlyDictionary<string, long> phaseTimingsMs, string? error, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE processing_jobs
            SET status = @status, rows_processed = @rowsProcessed,
                phase_timings = @phaseTimings::jsonb, error = @error, finished_at = now()
            WHERE id = @jobId
            """,
            new
            {
                jobId, status = succeeded ? "succeeded" : "failed", rowsProcessed,
                phaseTimings = JsonSerializer.Serialize(phaseTimingsMs), error
            }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE source_files
            SET status = @status, row_count = CASE WHEN @succeeded THEN @rowsProcessed ELSE row_count END
            WHERE id = @fileId
            """,
            new { fileId, status = succeeded ? "processed" : "failed", succeeded, rowsProcessed },
            tx, cancellationToken: ct));
        // The file.uploaded event has been consumed by this processing run.
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE outbox_events SET dispatched_at = now()
            WHERE type = 'file.uploaded' AND dispatched_at IS NULL
              AND payload->>'fileId' = @fileIdText
            """, new { fileIdText = fileId.ToString() }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task UpsertOrdersAsync(Guid workspaceId, IReadOnlyList<Order> orders, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO orders (workspace_id, external_order_id, amount_paise, currency, status, placed_at)
            VALUES (@workspaceId, @ExternalOrderId, @AmountPaise, @Currency, @Status, @PlacedAt)
            ON CONFLICT (workspace_id, external_order_id) DO UPDATE
                SET amount_paise = EXCLUDED.amount_paise, status = EXCLUDED.status,
                    placed_at = EXCLUDED.placed_at
            """,
            orders.Select(o => new
            {
                workspaceId, o.ExternalOrderId, AmountPaise = o.Amount.Paise,
                o.Amount.Currency, o.Status, o.PlacedAt
            }), tx, cancellationToken: ct));
        // Link any payments that arrived before their orders.
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE payments p SET order_id = o.id
            FROM orders o
            WHERE p.workspace_id = @workspaceId AND o.workspace_id = @workspaceId
              AND p.external_order_id = o.external_order_id AND p.order_id IS NULL
            """, new { workspaceId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    /// Returns payments that were duplicates (already ingested) so the caller
    /// can raise duplicate exceptions; first occurrence wins, never double-counted.
    public async Task<IReadOnlyList<Payment>> InsertPaymentsAsync(
        Guid workspaceId, IReadOnlyList<Payment> payments, CancellationToken ct = default)
    {
        var duplicates = new List<Payment>();
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var p in payments)
        {
            var insertedId = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
                INSERT INTO payments
                    (workspace_id, order_id, external_order_id, gateway, gateway_payment_id,
                     gross_paise, fee_paise, gst_on_fee_paise, tds_paise, status, captured_at)
                VALUES (@workspaceId,
                        (SELECT id FROM orders WHERE workspace_id = @workspaceId
                          AND external_order_id = @ExternalOrderId),
                        @ExternalOrderId, @Gateway, @GatewayPaymentId,
                        @GrossPaise, @FeePaise, @GstPaise, @TdsPaise, @Status, @CapturedAt)
                ON CONFLICT (workspace_id, gateway, gateway_payment_id) DO NOTHING
                RETURNING id
                """,
                new
                {
                    workspaceId, p.ExternalOrderId, p.Gateway, p.GatewayPaymentId,
                    GrossPaise = p.Gross.Paise, FeePaise = p.Fee.Paise,
                    GstPaise = p.GstOnFee.Paise, TdsPaise = p.Tds.Paise,
                    p.Status, p.CapturedAt
                }, tx, cancellationToken: ct));
            if (insertedId is null) duplicates.Add(p);
        }
        await tx.CommitAsync(ct);
        return duplicates;
    }

    public async Task ReplaceBankCreditsAsync(
        Guid workspaceId, Guid fileId, IReadOnlyList<BankCredit> credits, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Reprocessing the same file replaces its credits instead of doubling them.
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM bank_credits WHERE source_file_id = @fileId",
            new { fileId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO bank_credits (workspace_id, source_file_id, amount_paise, utr, narration, credited_at)
            VALUES (@workspaceId, @fileId, @AmountPaise, @Utr, @Narration, @CreditedAt)
            """,
            credits.Select(c => new
            {
                workspaceId, fileId, AmountPaise = c.Amount.Paise, c.Utr, c.Narration, c.CreditedAt
            }), tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task RaiseIngestDuplicatesAsync(
        Guid workspaceId, IReadOnlyList<Payment> duplicates, CancellationToken ct = default)
    {
        if (duplicates.Count == 0) return;
        await using var conn = Open();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO exceptions
                (workspace_id, type, amount_at_stake_paise, related_ref, detail, dedupe_key)
            VALUES (@workspaceId, 'duplicate', @AmountPaise, @RelatedRef, @Detail, @DedupeKey)
            ON CONFLICT (workspace_id, dedupe_key) WHERE dedupe_key IS NOT NULL DO NOTHING
            """,
            duplicates.Select(p => new
            {
                workspaceId, AmountPaise = p.Gross.Paise, RelatedRef = p.GatewayPaymentId,
                Detail = $"Duplicate {p.Gateway} payment in uploaded file; counted once.",
                DedupeKey = ExceptionTypes.IngestDuplicateKey(p.Gateway, p.GatewayPaymentId)
            }), cancellationToken: ct));
    }

    public async Task<GatewayConfig> GetGatewayConfigAsync(
        Guid workspaceId, string gateway, CancellationToken ct = default)
    {
        await using var conn = Open();
        var row = await conn.QuerySingleOrDefaultAsync<GatewayConfigRow>(new CommandDefinition("""
            SELECT gateway AS Gateway, fee_percent AS FeePercent, gst_percent AS GstPercent,
                   tds_percent AS TdsPercent, settlement_lag_days AS SettlementLagDays,
                   tolerance_paise AS TolerancePaise
            FROM gateway_configs WHERE workspace_id = @workspaceId AND gateway = @gateway
            """, new { workspaceId, gateway }, cancellationToken: ct));
        // Sensible Indian-gateway defaults until a workspace configures its own.
        return row is null
            ? new GatewayConfig(gateway, FeePercent: 2m, GstPercent: 18m, TdsPercent: 0m, SettlementLagDays: 2)
            : new GatewayConfig(row.Gateway, row.FeePercent, row.GstPercent, row.TdsPercent,
                row.SettlementLagDays, row.TolerancePaise);
    }

    private sealed record GatewayConfigRow(string Gateway, decimal FeePercent, decimal GstPercent,
        decimal TdsPercent, int SettlementLagDays, long TolerancePaise);

    public async Task<IReadOnlyList<OrderRow>> LoadOrdersAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<OrderDbRow>(new CommandDefinition("""
            SELECT id AS Id, external_order_id AS ExternalOrderId, amount_paise AS AmountPaise,
                   currency AS Currency, status AS Status, placed_at AS PlacedAt
            FROM orders WHERE workspace_id = @workspaceId
            """, new { workspaceId }, cancellationToken: ct));
        return rows.Select(r => new OrderRow(r.Id,
            new Order(r.ExternalOrderId, new Money(r.AmountPaise, r.Currency), r.Status, r.PlacedAt))).AsList();
    }

    private sealed record OrderDbRow(Guid Id, string ExternalOrderId, long AmountPaise,
        string Currency, string Status, DateTimeOffset PlacedAt);

    public async Task<IReadOnlyList<PaymentRow>> LoadPaymentsAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<PaymentDbRow>(new CommandDefinition("""
            SELECT id AS Id, gateway AS Gateway, gateway_payment_id AS GatewayPaymentId,
                   external_order_id AS ExternalOrderId, gross_paise AS GrossPaise,
                   fee_paise AS FeePaise, gst_on_fee_paise AS GstPaise, tds_paise AS TdsPaise,
                   status AS Status, captured_at AS CapturedAt
            FROM payments WHERE workspace_id = @workspaceId
            """, new { workspaceId }, cancellationToken: ct));
        return rows.Select(r => new PaymentRow(r.Id, new Payment(
            r.Gateway, r.GatewayPaymentId, r.ExternalOrderId,
            new Money(r.GrossPaise), new Money(r.FeePaise), new Money(r.GstPaise),
            new Money(r.TdsPaise), r.Status, r.CapturedAt))).AsList();
    }

    private sealed record PaymentDbRow(Guid Id, string Gateway, string GatewayPaymentId,
        string? ExternalOrderId, long GrossPaise, long FeePaise, long GstPaise, long TdsPaise,
        string Status, DateTimeOffset CapturedAt);

    public async Task<IReadOnlyList<BankCreditRow>> LoadBankCreditsAsync(
        Guid workspaceId, CancellationToken ct = default)
    {
        await using var conn = Open();
        var rows = await conn.QueryAsync<BankCreditDbRow>(new CommandDefinition("""
            SELECT id AS Id, amount_paise AS AmountPaise, utr AS Utr,
                   narration AS Narration, credited_at AS CreditedAt
            FROM bank_credits WHERE workspace_id = @workspaceId
            """, new { workspaceId }, cancellationToken: ct));
        return rows.Select(r => new BankCreditRow(r.Id,
            new BankCredit(new Money(r.AmountPaise), r.Utr, r.Narration, r.CreditedAt))).AsList();
    }

    private sealed record BankCreditDbRow(Guid Id, long AmountPaise, string? Utr,
        string Narration, DateTimeOffset CreditedAt);

    /// Upsert derived settlements (one per gateway per capture day) and
    /// replace their lines. Returns settlement id -> row id.
    public async Task<IReadOnlyDictionary<string, Guid>> SyncSettlementsAsync(
        Guid workspaceId, IReadOnlyList<SettlementSync> settlements,
        CancellationToken ct = default)
    {
        var ids = new Dictionary<string, Guid>();
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var settlement in settlements)
        {
            var id = await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
                INSERT INTO settlements
                    (workspace_id, gateway, gateway_settlement_id, amount_paise, expected_date)
                VALUES (@workspaceId, @Gateway, @SettlementId, @AmountPaise, @ExpectedDate::date)
                ON CONFLICT (workspace_id, gateway, gateway_settlement_id)
                DO UPDATE SET amount_paise = EXCLUDED.amount_paise,
                              expected_date = EXCLUDED.expected_date
                RETURNING id
                """,
                new
                {
                    workspaceId, settlement.Gateway, settlement.SettlementId,
                    settlement.AmountPaise,
                    ExpectedDate = settlement.ExpectedDate.ToString("yyyy-MM-dd")
                }, tx, cancellationToken: ct));
            ids[settlement.SettlementId] = id;

            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM settlement_lines WHERE settlement_id = @id",
                new { id }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO settlement_lines (settlement_id, payment_id, type, amount_paise)
                VALUES (@id, @PaymentId, 'payment', @NetPaise)
                """,
                settlement.Lines.Select(l => new { id, l.PaymentId, l.NetPaise }),
                tx, cancellationToken: ct));
        }
        await tx.CommitAsync(ct);
        return ids;
    }

    /// Persist one matching run: system matches are replaced wholesale;
    /// match exceptions upsert by dedupe key (lifecycle preserved) and
    /// stale open ones — problems that no longer exist — are cleared.
    public async Task PersistMatchingRunAsync(
        Guid workspaceId,
        IReadOnlyList<(Match Match, Guid PaymentId, Guid OrderId)> matches,
        IReadOnlyList<SettlementBankMatchRow> settlementMatches,
        IReadOnlyList<MatchException> exceptions,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM match_items WHERE match_id IN
                (SELECT id FROM matches WHERE workspace_id = @workspaceId AND created_by = 'system');
            DELETE FROM matches WHERE workspace_id = @workspaceId AND created_by = 'system';
            """, new { workspaceId }, tx, cancellationToken: ct));

        foreach (var (match, paymentId, orderId) in matches)
        {
            var matchId = await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
                INSERT INTO matches (workspace_id, rule, confidence, created_by)
                VALUES (@workspaceId, @Rule, 1, 'system') RETURNING id
                """, new { workspaceId, match.Rule }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO match_items (match_id, item_type, item_id, amount_paise) VALUES
                    (@matchId, 'payment', @paymentId, @AmountPaise),
                    (@matchId, 'order', @orderId, @AmountPaise)
                """, new { matchId, paymentId, orderId, AmountPaise = match.Amount.Paise },
                tx, cancellationToken: ct));
        }

        foreach (var sm in settlementMatches)
        {
            var matchId = await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
                INSERT INTO matches (workspace_id, rule, confidence, created_by)
                VALUES (@workspaceId, 'settlement_bank_amount_window', 0.95, 'system') RETURNING id
                """, new { workspaceId }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO match_items (match_id, item_type, item_id, amount_paise) VALUES
                    (@matchId, 'settlement', @SettlementId, @AmountPaise),
                    (@matchId, 'bank_credit', @CreditId, @AmountPaise)
                """, new { matchId, sm.SettlementId, sm.CreditId, sm.AmountPaise },
                tx, cancellationToken: ct));
            // Stamp the bank's UTR on the settlement: money confirmed landed.
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE settlements SET status = 'settled', utr = @Utr, settled_at = @CreditedAt
                WHERE id = @SettlementId
                """, new { sm.SettlementId, sm.Utr, sm.CreditedAt }, tx, cancellationToken: ct));
        }
        var matchedSettlementIds = settlementMatches.Select(m => m.SettlementId).ToArray();
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE settlements SET status = 'expected', utr = NULL, settled_at = NULL
            WHERE workspace_id = @workspaceId AND id <> ALL(@matchedSettlementIds)
            """, new { workspaceId, matchedSettlementIds }, tx, cancellationToken: ct));

        foreach (var ex in exceptions)
        {
            var row = await conn.QuerySingleAsync<ExceptionUpsertRow>(new CommandDefinition("""
                INSERT INTO exceptions
                    (workspace_id, type, amount_at_stake_paise, related_ref, detail, dedupe_key)
                VALUES (@workspaceId, @Type, @AmountPaise, @RelatedRef, @Detail, @DedupeKey)
                ON CONFLICT (workspace_id, dedupe_key) WHERE dedupe_key IS NOT NULL
                DO UPDATE SET amount_at_stake_paise = EXCLUDED.amount_at_stake_paise,
                              detail = EXCLUDED.detail
                RETURNING id AS Id, (xmax = 0) AS Inserted
                """,
                new
                {
                    workspaceId, Type = ex.Type.ToDbString(), AmountPaise = ex.AmountAtStake.Paise,
                    ex.RelatedRef, ex.Detail, DedupeKey = ExceptionTypes.MatchDedupeKey(ex)
                }, tx, cancellationToken: ct));
            if (row.Inserted)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO exception_events (exception_id, actor, action, note)
                    VALUES (@exceptionId, 'system', 'detected', @note)
                    """, new { exceptionId = row.Id, note = ex.Detail }, tx, cancellationToken: ct));
            }
        }

        // Stale open system exceptions (problem no longer exists) are
        // cleared — but never one a human has touched, and its system
        // audit events go first (FK). E.g. an unmatched_credit whose
        // bank credit row was replaced by reprocessing.
        var currentKeys = exceptions.Select(ExceptionTypes.MatchDedupeKey).ToArray();
        const string staleWhere = """
            workspace_id = @workspaceId AND status = 'open'
              AND (dedupe_key LIKE 'system:match:%'
                   OR dedupe_key LIKE 'system:settlement:%'
                   OR dedupe_key LIKE 'system:bank:%')
              AND dedupe_key <> ALL(@currentKeys)
              AND NOT EXISTS (SELECT 1 FROM exception_events e
                              WHERE e.exception_id = exceptions.id AND e.actor <> 'system')
            """;
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM exception_events WHERE exception_id IN " +
            $"(SELECT id FROM exceptions WHERE {staleWhere})",
            new { workspaceId, currentKeys }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM exceptions WHERE {staleWhere}",
            new { workspaceId, currentKeys }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
    }

    private sealed record ExceptionUpsertRow(Guid Id, bool Inserted);
}
