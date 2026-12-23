using Hisab.Domain;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class MatchingTests
{
    private static readonly GatewayConfig Cfg = new("razorpay", 2m, 18m, 0m, 2);
    private readonly MatchingEngine _engine = new(Cfg);
    private static Payment Pay(string id, string order, decimal gross, decimal fee, decimal gst, string status = "captured") =>
        new("razorpay", id, order, Money.FromRupees(gross), Money.FromRupees(fee),
            Money.FromRupees(gst), Money.FromRupees(0), status, DateTimeOffset.UtcNow);

    [Test] public void ExactMatch_WhenFeesCorrect()
    {
        var orders = new[] { new Order("o1", Money.FromRupees(1000), "paid", DateTimeOffset.UtcNow) };
        var (matches, exceptions) = _engine.MatchPaymentsToOrders(orders, new[] { Pay("p1", "o1", 1000, 20, 3.60m) });
        Assert.That(matches, Has.Count.EqualTo(1)); Assert.That(exceptions, Is.Empty);
    }
    [Test] public void FeeDrift_WhenGatewayOvercharges()
    {
        var orders = new[] { new Order("o1", Money.FromRupees(1000), "paid", DateTimeOffset.UtcNow) };
        var (_, exceptions) = _engine.MatchPaymentsToOrders(orders, new[] { Pay("p1", "o1", 1000, 25, 4.50m) });
        Assert.That(exceptions.Single().Type, Is.EqualTo(ExceptionType.FeeDrift));
    }
    [Test] public void DuplicatePayment_CountedOnce()
    {
        var orders = new[] { new Order("o1", Money.FromRupees(1000), "paid", DateTimeOffset.UtcNow) };
        var p = Pay("p1", "o1", 1000, 20, 3.60m);
        var (matches, exceptions) = _engine.MatchPaymentsToOrders(orders, new[] { p, p });
        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(exceptions.Single().Type, Is.EqualTo(ExceptionType.Duplicate));
    }
    [Test] public void MissingSettlement_WhenNoBankCredit()
    {
        var s = new Settlement("razorpay", "setl_1", Money.FromRupees(976.40m), "UTR123",
            DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-10)), null);
        var (_, exceptions) = _engine.MatchSettlementsToBank(new[] { s },
            Array.Empty<BankCredit>(), DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.That(exceptions.Single().Type, Is.EqualTo(ExceptionType.LateSettlement));
    }
}
