using Hisab.Domain;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class SettlementMatchingTests
{
    private static Payment Captured(string id, long gross, string day, string status = "captured") =>
        new("razorpay", id, "ord_" + id, new Money(gross), new Money(gross / 50),
            new Money(gross / 50 * 18 / 100), new Money(0), status,
            DateTimeOffset.Parse($"{day}T10:05:00Z"));

    [Test]
    public void Groups_captured_payments_by_day_net_of_fees()
    {
        var groups = SettlementMatching.GroupPayments(new[]
        {
            Captured("pay_1", 100_000, "2026-12-01"),
            Captured("pay_2", 50_000, "2026-12-01"),
            Captured("pay_3", 70_000, "2026-12-02"),
            Captured("pay_4", 90_000, "2026-12-01", "refunded")
        });

        Assert.That(groups.Count, Is.EqualTo(2));
        Assert.That(groups[0].SettlementId, Is.EqualTo("razorpay:2026-12-01"));
        Assert.That(groups[0].Amount.Paise,
            Is.EqualTo(100_000 - 2_000 - 360 + 50_000 - 1_000 - 180));
        Assert.That(groups[0].ExpectedDate(2), Is.EqualTo(new DateOnly(2026, 12, 3)));
    }

    private static SettlementCandidate Settlement(string day, long amount) =>
        new($"razorpay:{day}", "razorpay", amount, DateOnly.Parse(day).AddDays(2));

    private static BankCreditCandidate Credit(string utr, long amount, string day) =>
        new(utr, amount, DateOnly.Parse(day), "RAZORPAY SETTLEMENT");

    [Test]
    public void Matches_exact_amount_inside_window_and_flags_missing_and_unmatched()
    {
        var outcome = SettlementMatching.Match(
            new[] { Settlement("2026-12-01", 100_000), Settlement("2026-12-02", 200_000) },
            new[]
            {
                Credit("UTR1", 100_000, "2026-12-03"),
                Credit("UTR9", 500_000, "2026-12-04") // unknown payer
            });

        Assert.That(outcome.Matches.Count, Is.EqualTo(1));
        Assert.That(outcome.Matches[0].Late, Is.False);
        Assert.That(outcome.Missing.Select(m => m.Ref),
            Is.EqualTo(new[] { "razorpay:2026-12-02" }));
        Assert.That(outcome.UnmatchedCredits.Select(c => c.Ref), Is.EqualTo(new[] { "UTR9" }));
    }

    [Test]
    public void Settlement_beyond_bank_horizon_is_not_missing_yet()
    {
        var outcome = SettlementMatching.Match(
            new[] { Settlement("2026-12-10", 100_000) },
            new[] { Credit("UTR1", 999, "2026-12-05") });

        Assert.That(outcome.Missing, Is.Empty);
    }

    [Test]
    public void Late_landing_is_matched_but_flagged()
    {
        var outcome = SettlementMatching.Match(
            new[] { Settlement("2026-12-01", 100_000) },
            new[] { Credit("UTR1", 100_000, "2026-12-08") }); // expected 12-03

        Assert.That(outcome.Matches.Count, Is.EqualTo(1));
        Assert.That(outcome.Matches[0].Late, Is.True);
    }

    [Test]
    public void Each_credit_is_claimed_once_closest_date_wins()
    {
        var outcome = SettlementMatching.Match(
            new[] { Settlement("2026-12-01", 100_000), Settlement("2026-12-02", 100_000) },
            new[] { Credit("UTR1", 100_000, "2026-12-04") });

        Assert.That(outcome.Matches.Count, Is.EqualTo(1));
        Assert.That(outcome.Matches[0].SettlementRef, Is.EqualTo("razorpay:2026-12-02"));
    }
}
