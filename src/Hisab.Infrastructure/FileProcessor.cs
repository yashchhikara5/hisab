using System.Diagnostics;
using Hisab.Domain;
using Microsoft.Extensions.Logging;

namespace Hisab.Infrastructure;

/// Processes one uploaded file end to end under a lease lock:
/// claim -> stream-parse in bounded batches -> idempotent upserts ->
/// matching run -> persist matches/exceptions -> phase timings.
/// Safe to replay after a crash at any point (ADR 0003/0007).
public sealed class FileProcessor(
    ProcessingStore store,
    MatchStore matchStore,
    ILeaseLock leaseLock,
    IFileStorage storage,
    ILogger<FileProcessor> logger,
    string instanceId)
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private const int BatchSize = 1000;

    /// Returns false if another worker holds the lease (not an error).
    public async Task<bool> ProcessAsync(SourceFileRecord file, CancellationToken ct = default)
    {
        var lockKey = $"file:{file.Id}";
        if (!await leaseLock.TryAcquireAsync(lockKey, instanceId, Lease, ct))
        {
            logger.LogDebug("File {FileId} is leased by another worker; skipping", file.Id);
            return false;
        }

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatLoopAsync(lockKey, heartbeatCts.Token);
        try
        {
            if (!await store.TryMarkProcessingAsync(file.Id, ct))
                return false; // already processed/failed by someone else

            var jobId = await store.StartJobAsync(file.Id, ct);
            var timings = new Dictionary<string, long>();
            var rows = 0;
            try
            {
                var ingestWatch = Stopwatch.StartNew();
                rows = await IngestAsync(file, ct);
                timings["ingestMs"] = ingestWatch.ElapsedMilliseconds;

                var matchWatch = Stopwatch.StartNew();
                await RunMatchingSerializedAsync(file.WorkspaceId, ct);
                timings["matchMs"] = matchWatch.ElapsedMilliseconds;

                await store.FinishJobAsync(jobId, file.Id, succeeded: true, rows, timings, null, ct);
                logger.LogInformation(
                    "Processed {FileName} ({SourceType}): {Rows} rows, ingest {IngestMs}ms, match {MatchMs}ms",
                    file.OriginalFilename, file.SourceType, rows, timings["ingestMs"], timings["matchMs"]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Processing failed for {FileName} ({FileId})",
                    file.OriginalFilename, file.Id);
                await store.FinishJobAsync(jobId, file.Id, succeeded: false, rows, timings,
                    ex.Message, CancellationToken.None);
            }
            return true;
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
            await leaseLock.ReleaseAsync(lockKey, instanceId, CancellationToken.None);
        }
    }

    private async Task HeartbeatLoopAsync(string lockKey, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            if (!await leaseLock.HeartbeatAsync(lockKey, instanceId, Lease, ct))
                logger.LogWarning("Lost lease {LockKey}; another worker may take over", lockKey);
        }
    }

    private async Task<int> IngestAsync(SourceFileRecord file, CancellationToken ct)
    {
        if (!SourceTypes.TryParse(file.SourceType, out var type))
            throw new InvalidDataException($"Unknown source type '{file.SourceType}'.");

        await using var stream = storage.OpenRead(file.StorageKey);
        var rows = 0;

        switch (type)
        {
            case SourceType.Orders:
                await foreach (var batch in BatchesAsync(Parsers.OrdersAsync(stream, ct), ct))
                {
                    await store.UpsertOrdersAsync(file.WorkspaceId, batch, ct);
                    rows += batch.Count;
                }
                break;

            case SourceType.GatewaySettlement:
                if (file.Gateway != "razorpay")
                    throw new NotSupportedException(
                        $"Settlement parser for '{file.Gateway}' is not implemented yet (Razorpay first).");
                // A duplicate is the same payment twice in THIS file.
                // Payments already ingested by an earlier run are replay,
                // not duplicates — reprocessing must stay silent.
                var seenInFile = new HashSet<string>();
                await foreach (var batch in BatchesAsync(Parsers.RazorpaySettlementsAsync(stream, ct), ct))
                {
                    var repeatedInFile = batch
                        .Where(p => !seenInFile.Add(p.GatewayPaymentId)).ToList();
                    await store.InsertPaymentsAsync(file.WorkspaceId, batch, ct);
                    await store.RaiseIngestDuplicatesAsync(file.WorkspaceId, repeatedInFile, ct);
                    rows += batch.Count;
                }
                break;

            case SourceType.BankStatement:
                // Default column map matches samples/bank_statement.csv;
                // saved per-bank mappings come with the import-mapping UI.
                var columnMap = new Dictionary<string, string>
                {
                    ["date"] = "date", ["narration"] = "narration",
                    ["utr"] = "utr", ["credit"] = "credit"
                };
                var credits = new List<BankCredit>();
                await foreach (var credit in Parsers.BankStatementAsync(stream, columnMap, ct))
                    credits.Add(credit);
                await store.ReplaceBankCreditsAsync(file.WorkspaceId, file.Id, credits, ct);
                rows = credits.Count;
                break;
        }
        return rows;
    }

    /// Matching recomputes the whole workspace, so concurrent files in
    /// one workspace must not run it simultaneously — they delete and
    /// re-insert the same matches and lock-thrash (100k benchmark).
    /// A per-workspace lease serializes runs; ingest stays parallel.
    private async Task RunMatchingSerializedAsync(Guid workspaceId, CancellationToken ct)
    {
        var lockKey = $"matching:{workspaceId}";
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        while (!await leaseLock.TryAcquireAsync(lockKey, instanceId, Lease, ct))
        {
            if (DateTimeOffset.UtcNow > deadline)
                throw new TimeoutException($"Matching lease for workspace {workspaceId} not acquired in 10 minutes.");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatLoopAsync(lockKey, heartbeatCts.Token);
        try
        {
            await store.LinkPaymentsToOrdersAsync(workspaceId, ct);
            await RunMatchingAsync(workspaceId, ct);
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
            await leaseLock.ReleaseAsync(lockKey, instanceId, CancellationToken.None);
        }
    }

    /// Full matching run across the workspace: payments <-> orders
    /// (rules 1, 2, 4), then settlement grouping + settlement <-> bank
    /// (rules 3, 5, 6). Recomputed wholesale after every file; matches
    /// are replaced, exceptions upsert by dedupe key.
    private async Task RunMatchingAsync(Guid workspaceId, CancellationToken ct)
    {
        var orders = await store.LoadOrdersAsync(workspaceId, ct);
        var payments = await store.LoadPaymentsAsync(workspaceId, ct);
        var credits = await store.LoadBankCreditsAsync(workspaceId, ct);
        if (payments.Count == 0 && credits.Count == 0) return;

        var orderIdByRef = orders.ToDictionary(o => o.Order.ExternalOrderId, o => o.Id);
        var paymentIdByRef = payments.ToDictionary(p => p.Payment.GatewayPaymentId, p => p.Id);
        var paymentByRef = payments.ToDictionary(p => p.Payment.GatewayPaymentId, p => p.Payment);

        var allMatches = new List<(Match, Guid, Guid)>();
        var allExceptions = new List<MatchException>();
        var settlementSyncs = new List<SettlementSync>();
        var settlementCandidates = new List<SettlementCandidate>();

        foreach (var group in payments.GroupBy(p => p.Payment.Gateway))
        {
            var config = await store.GetGatewayConfigAsync(workspaceId, group.Key, ct);
            var engine = new MatchingEngine(config);
            var (matches, exceptions) = engine.MatchPaymentsToOrders(
                orders.Select(o => o.Order).ToList(),
                group.Select(p => p.Payment).ToList());

            foreach (var match in matches)
            {
                if (paymentIdByRef.TryGetValue(match.LeftRef, out var paymentId)
                    && orderIdByRef.TryGetValue(match.RightRef, out var orderId))
                    allMatches.Add((match, paymentId, orderId));
            }
            allExceptions.AddRange(exceptions);

            foreach (var settlement in SettlementMatching.GroupPayments(
                         group.Select(p => p.Payment)))
            {
                var expected = settlement.ExpectedDate(config.SettlementLagDays);
                settlementSyncs.Add(new SettlementSync(
                    settlement.Gateway, settlement.SettlementId, settlement.Amount.Paise,
                    expected,
                    settlement.PaymentRefs
                        .Select(r => (paymentIdByRef[r], paymentByRef[r].Net.Paise)).ToList()));
                settlementCandidates.Add(new SettlementCandidate(
                    settlement.SettlementId, settlement.Gateway,
                    settlement.Amount.Paise, expected));
            }
        }

        var settlementIds = await store.SyncSettlementsAsync(workspaceId, settlementSyncs, ct);
        var creditById = credits.ToDictionary(c => c.Id.ToString(), c => c);
        var outcome = SettlementMatching.Match(
            settlementCandidates,
            credits.Select(c => new BankCreditCandidate(
                c.Id.ToString(), c.Credit.Amount.Paise,
                DateOnly.FromDateTime(c.Credit.CreditedAt.UtcDateTime),
                c.Credit.Narration)).ToList());

        var settlementMatches = outcome.Matches.Select(m =>
        {
            var credit = creditById[m.CreditRef];
            return new SettlementBankMatchRow(
                settlementIds[m.SettlementRef], credit.Id, m.AmountPaise,
                credit.Credit.Utr, credit.Credit.CreditedAt);
        }).ToList();

        foreach (var match in outcome.Matches.Where(m => m.Late))
        {
            allExceptions.Add(new MatchException(
                ExceptionType.LateSettlement, new Money(match.AmountPaise),
                $"Settlement {match.SettlementRef} landed more than " +
                $"{SettlementMatching.LateGraceDays} days after its expected date.",
                match.SettlementRef, ExceptionTypes.LateSettlementKey(match.SettlementRef)));
        }
        foreach (var missing in outcome.Missing)
        {
            allExceptions.Add(new MatchException(
                ExceptionType.MissingSettlement, new Money(missing.AmountPaise),
                $"Settlement {missing.Ref} expected {missing.ExpectedDate:yyyy-MM-dd} " +
                "has no matching bank credit.",
                missing.Ref, ExceptionTypes.MissingSettlementKey(missing.Ref)));
        }
        foreach (var credit in outcome.UnmatchedCredits)
        {
            var row = creditById[credit.Ref];
            allExceptions.Add(new MatchException(
                ExceptionType.UnmatchedCredit, new Money(credit.AmountPaise),
                $"Bank credit '{row.Credit.Narration}'" +
                (row.Credit.Utr is null ? "" : $" (UTR {row.Credit.Utr})") +
                " matches no settlement.",
                row.Credit.Utr ?? credit.Ref,
                // Stable identity: UTR survives bank-file reprocessing,
                // the credit row id does not.
                ExceptionTypes.UnmatchedCreditKey(row.Credit.Utr ?? credit.Ref)));
        }

        // Human decisions win over recompute: manually matched payments/
        // orders are not re-matched by the engine, excluded pairs are
        // not recreated, and exceptions about manually matched payments
        // stay resolved.
        var (manualPayments, manualOrders, exclusions) =
            await matchStore.LoadManualOverridesAsync(workspaceId, ct);
        allMatches.RemoveAll(m =>
            manualPayments.Contains(m.Item1.LeftRef)
            || manualOrders.Contains(m.Item1.RightRef)
            || exclusions.Contains((m.Item1.LeftRef, m.Item1.RightRef)));
        allExceptions.RemoveAll(e => manualPayments.Contains(e.RelatedRef));

        await store.PersistMatchingRunAsync(
            workspaceId, allMatches, settlementMatches, allExceptions, ct);
        logger.LogInformation(
            "Matching run for workspace {WorkspaceId}: {Matches} payment matches, " +
            "{SettlementMatches} settlement matches, {Exceptions} exceptions",
            workspaceId, allMatches.Count, settlementMatches.Count, allExceptions.Count);
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> BatchesAsync<T>(
        IAsyncEnumerable<T> source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var batch = new List<T>(BatchSize);
        await foreach (var item in source.WithCancellation(ct))
        {
            batch.Add(item);
            if (batch.Count == BatchSize)
            {
                yield return batch;
                batch = new List<T>(BatchSize);
            }
        }
        if (batch.Count > 0) yield return batch;
    }
}
