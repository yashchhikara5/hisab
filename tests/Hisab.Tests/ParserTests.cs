using System.Text;
using Hisab.Domain;
using Hisab.Infrastructure;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class ParserTests
{
    private static MemoryStream Csv(string content) => new(Encoding.UTF8.GetBytes(content));

    [Test]
    public async Task Orders_parse_to_paise()
    {
        var orders = new List<Order>();
        await foreach (var o in Parsers.OrdersAsync(Csv(
            "order_id,amount,status,placed_at\nord_1,499.00,paid,2026-11-24T10:00:00Z\n")))
            orders.Add(o);
        Assert.That(orders, Has.Count.EqualTo(1));
        Assert.That(orders[0].Amount.Paise, Is.EqualTo(49900));
        Assert.That(orders[0].ExternalOrderId, Is.EqualTo("ord_1"));
    }

    [Test]
    public async Task Razorpay_settlements_parse_fee_gst_tds()
    {
        var payments = new List<Payment>();
        await foreach (var p in Parsers.RazorpaySettlementsAsync(Csv(
            "payment_id,order_id,amount,fee,gst,tds,status,created_at\n" +
            "pay_1,ord_1,1000.00,20.00,3.60,0.00,captured,2026-11-24T10:05:00Z\n")))
            payments.Add(p);
        Assert.That(payments, Has.Count.EqualTo(1));
        Assert.That(payments[0].Net.Paise, Is.EqualTo(97640));
        Assert.That(payments[0].Gateway, Is.EqualTo("razorpay"));
    }

    [Test]
    public async Task Bank_statement_skips_debit_only_rows()
    {
        var map = new Dictionary<string, string>
        {
            ["date"] = "date", ["narration"] = "narration", ["utr"] = "utr", ["credit"] = "credit"
        };
        var credits = new List<BankCredit>();
        await foreach (var c in Parsers.BankStatementAsync(Csv(
            "date,narration,utr,credit\n" +
            "2026-11-26,RAZORPAY SETTLEMENT,UTR1,18729.24\n" +
            "2026-11-26,OFFICE RENT,,\n"), map))
            credits.Add(c);
        Assert.That(credits, Has.Count.EqualTo(1));
        Assert.That(credits[0].Utr, Is.EqualTo("UTR1"));
        Assert.That(credits[0].Amount.Paise, Is.EqualTo(1872924));
    }
}

[TestFixture]
public class ExceptionDedupeKeyTests
{
    [Test]
    public void Match_keys_are_stable_and_typed()
    {
        var ex = new MatchException(ExceptionType.FeeDrift, new Money(150), "drift", "pay_1");
        Assert.That(ExceptionTypes.MatchDedupeKey(ex),
            Is.EqualTo("system:match:fee_drift:pay_1"));
    }

    [Test]
    public void Ingest_duplicate_keys_are_gateway_scoped()
    {
        Assert.That(ExceptionTypes.IngestDuplicateKey("razorpay", "pay_1"),
            Is.EqualTo("system:ingest:duplicate:razorpay:pay_1"));
    }
}
