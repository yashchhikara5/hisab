namespace Hisab.Domain;

public static class FeeCalculator
{
    public static (Money Fee, Money Gst, Money Tds) Expected(Money gross, GatewayConfig cfg)
    {
        var fee = Money.FromRupees(gross.Rupees * cfg.FeePercent / 100m, gross.Currency);
        var gst = Money.FromRupees(fee.Rupees * cfg.GstPercent / 100m, gross.Currency);
        var tds = Money.FromRupees(gross.Rupees * cfg.TdsPercent / 100m, gross.Currency);
        return (fee, gst, tds);
    }
}

/// Deterministic, explainable matching (ADR 0002). Rules run in priority order;
/// every match and exception records why it exists. Nothing is silently dropped.
public sealed class MatchingEngine(GatewayConfig config)
{
    public (IReadOnlyList<Match> Matches, IReadOnlyList<MatchException> Exceptions) MatchPaymentsToOrders(
        IReadOnlyList<Order> orders, IReadOnlyList<Payment> payments)
    {
        var matches = new List<Match>(); var exceptions = new List<MatchException>();
        var ordersById = orders.ToDictionary(o => o.ExternalOrderId);
        var seen = new HashSet<string>();

        foreach (var p in payments)
        {
            if (!seen.Add($"{p.Gateway}:{p.GatewayPaymentId}"))
            {
                exceptions.Add(new(ExceptionType.Duplicate, p.Gross,
                    "Same gateway payment seen twice; counted once.", p.GatewayPaymentId));
                continue;
            }
            if (p.Status == "refunded" && (p.ExternalOrderId is null || !ordersById.ContainsKey(p.ExternalOrderId)))
            {
                exceptions.Add(new(ExceptionType.OrphanRefund, p.Gross,
                    "Refund with no original order.", p.GatewayPaymentId));
                continue;
            }
            if (p.ExternalOrderId is null || !ordersById.TryGetValue(p.ExternalOrderId, out var order))
            {
                exceptions.Add(new(ExceptionType.AmountMismatch, p.Gross,
                    "Payment with no matching order.", p.GatewayPaymentId));
                continue;
            }
            if ((order.Amount - p.Gross).Abs().Paise > config.TolerancePaise)
            {
                exceptions.Add(new(ExceptionType.AmountMismatch, (order.Amount - p.Gross).Abs(),
                    $"Order {order.Amount.Rupees} vs payment {p.Gross.Rupees}.", p.GatewayPaymentId));
                continue;
            }
            var (fee, gst, tds) = FeeCalculator.Expected(p.Gross, config);
            var drift = (p.Fee - fee).Abs().Paise + (p.GstOnFee - gst).Abs().Paise + (p.Tds - tds).Abs().Paise;
            if (drift > config.TolerancePaise)
                exceptions.Add(new(ExceptionType.FeeDrift, new Money(drift),
                    $"Expected fee {fee.Rupees}+GST {gst.Rupees}+TDS {tds.Rupees}, got {p.Fee.Rupees}+{p.GstOnFee.Rupees}+{p.Tds.Rupees}.",
                    p.GatewayPaymentId));
            else
                matches.Add(new Match("exact", p.GatewayPaymentId, order.ExternalOrderId, p.Net));
        }
        return (matches, exceptions);
    }

    public (IReadOnlyList<Match> Matches, IReadOnlyList<MatchException> Exceptions) MatchSettlementsToBank(
        IReadOnlyList<Settlement> settlements, IReadOnlyList<BankCredit> credits, DateOnly today)
    {
        var matches = new List<Match>(); var exceptions = new List<MatchException>();
        var byUtr = credits.Where(c => c.Utr is not null).ToDictionary(c => c.Utr!);
        var used = new HashSet<BankCredit>();

        foreach (var s in settlements)
        {
            BankCredit? hit = s.Utr is not null && byUtr.TryGetValue(s.Utr, out var c) ? c
                : credits.FirstOrDefault(c => !used.Contains(c)
                    && (c.Amount - s.Amount).Abs().Paise <= config.TolerancePaise
                    && Math.Abs(DateOnly.FromDateTime(c.CreditedAt.Date).DayNumber - s.ExpectedDate.DayNumber) <= 5);
            if (hit is null)
            {
                var late = today.DayNumber - s.ExpectedDate.DayNumber > config.SettlementLagDays + 2;
                exceptions.Add(new(late ? ExceptionType.LateSettlement : ExceptionType.MissingSettlement,
                    s.Amount, $"No bank credit found for settlement {s.GatewaySettlementId}.", s.GatewaySettlementId));
            }
            else if ((hit.Amount - s.Amount).Abs().Paise > config.TolerancePaise)
                exceptions.Add(new(ExceptionType.AmountMismatch, (hit.Amount - s.Amount).Abs(),
                    $"Settlement {s.Amount.Rupees} vs bank credit {hit.Amount.Rupees}.", s.GatewaySettlementId));
            else { used.Add(hit); matches.Add(new Match(s.Utr is not null ? "utr" : "amount_window",
                    s.GatewaySettlementId, hit.Utr ?? hit.Narration, s.Amount)); }
        }
        foreach (var c in credits.Where(c => !used.Contains(c)))
            exceptions.Add(new(ExceptionType.UnmatchedCredit, c.Amount,
                "Bank credit with no settlement.", c.Utr ?? c.Narration));
        return (matches, exceptions);
    }
}
