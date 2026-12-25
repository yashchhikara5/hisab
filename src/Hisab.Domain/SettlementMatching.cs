namespace Hisab.Domain;

/// A day's captured payments for one gateway, net of fee/GST/TDS — the
/// amount the gateway should land in the bank as one settlement.
public sealed record SettlementGroup(
    string Gateway, DateOnly CapturedDate, Money Amount,
    IReadOnlyList<string> PaymentRefs)
{
    public string SettlementId => $"{Gateway}:{CapturedDate:yyyy-MM-dd}";
    public DateOnly ExpectedDate(int lagDays) => CapturedDate.AddDays(lagDays);
}

public sealed record SettlementCandidate(
    string Ref, string Gateway, long AmountPaise, DateOnly ExpectedDate);

public sealed record BankCreditCandidate(
    string Ref, long AmountPaise, DateOnly CreditedDate, string Narration);

public sealed record SettlementBankMatch(
    string SettlementRef, string CreditRef, long AmountPaise, bool Late);

public sealed record SettlementMatchOutcome(
    IReadOnlyList<SettlementBankMatch> Matches,
    IReadOnlyList<SettlementCandidate> Missing,
    IReadOnlyList<BankCreditCandidate> UnmatchedCredits);

/// Settlement grouping + settlement<->bank matching (rules 3, 5, 6).
/// Gateways settle a day's captures as one bank credit T+lag days later;
/// the credit is identified by exact amount inside a date window (the
/// UTR is only known once matched, then stamped on the settlement).
public static class SettlementMatching
{
    /// Credits may land a little early or up to a week late (weekends,
    /// bank holidays) and still be the same settlement.
    public const int WindowBeforeDays = 2;
    public const int WindowAfterDays = 7;
    /// Matched but later than this past the expected date = late settlement.
    public const int LateGraceDays = 3;

    public static IReadOnlyList<SettlementGroup> GroupPayments(IEnumerable<Payment> payments) =>
        payments
            .Where(p => p.Status == "captured")
            .GroupBy(p => (p.Gateway, Date: DateOnly.FromDateTime(p.CapturedAt.UtcDateTime)))
            .Select(g => new SettlementGroup(
                g.Key.Gateway, g.Key.Date,
                new Money(g.Sum(p => p.Net.Paise)),
                g.Select(p => p.GatewayPaymentId).ToList()))
            .OrderBy(g => g.CapturedDate)
            .ToList();

    /// Closest-pair-first: every (settlement, credit) pair of exactly the
    /// same amount inside the window is ranked by date distance, and
    /// pairs claim in that order — an exact-date fit beats an earlier
    /// settlement that merely tolerates the credit.
    /// A settlement is only "missing" once bank data covers its expected
    /// date; a credit is only "unmatched" once settlement data covers
    /// its credited date — otherwise the other file simply hasn't
    /// been uploaded yet.
    public static SettlementMatchOutcome Match(
        IReadOnlyList<SettlementCandidate> settlements,
        IReadOnlyList<BankCreditCandidate> credits)
    {
        var remaining = credits.ToList();
        var matches = new List<SettlementBankMatch>();
        var missing = new List<SettlementCandidate>();

        var bankHorizon = credits.Count == 0 ? (DateOnly?)null : credits.Max(c => c.CreditedDate);
        var settlementHorizon = settlements.Count == 0
            ? (DateOnly?)null : settlements.Max(s => s.ExpectedDate);

        var pairs = settlements
            .SelectMany(settlement => remaining
                .Where(c => c.AmountPaise == settlement.AmountPaise
                            && c.CreditedDate >= settlement.ExpectedDate.AddDays(-WindowBeforeDays)
                            && c.CreditedDate <= settlement.ExpectedDate.AddDays(WindowAfterDays))
                .Select(c => (Settlement: settlement, Credit: c,
                    Distance: Math.Abs(c.CreditedDate.DayNumber - settlement.ExpectedDate.DayNumber))))
            .OrderBy(p => p.Distance)
            .ThenBy(p => p.Settlement.ExpectedDate)
            .ThenBy(p => p.Credit.CreditedDate);

        var claimedSettlements = new HashSet<string>();
        foreach (var (settlement, credit, _) in pairs)
        {
            if (claimedSettlements.Contains(settlement.Ref) || !remaining.Contains(credit))
                continue;
            claimedSettlements.Add(settlement.Ref);
            remaining.Remove(credit);
            matches.Add(new SettlementBankMatch(
                settlement.Ref, credit.Ref, settlement.AmountPaise,
                Late: credit.CreditedDate > settlement.ExpectedDate.AddDays(LateGraceDays)));
        }

        missing.AddRange(settlements.Where(s =>
            !claimedSettlements.Contains(s.Ref)
            && bankHorizon is not null && s.ExpectedDate <= bankHorizon));

        var unmatched = settlementHorizon is null
            ? new List<BankCreditCandidate>()
            : remaining.Where(c => c.CreditedDate <= settlementHorizon).ToList();

        return new SettlementMatchOutcome(matches, missing, unmatched);
    }
}
