using Hisab.Domain;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class ExceptionLifecycleTests
{
    [TestCase(ExceptionStatus.Open, ExceptionStatus.Investigating, true)]
    [TestCase(ExceptionStatus.Open, ExceptionStatus.Resolved, true)]
    [TestCase(ExceptionStatus.Open, ExceptionStatus.WrittenOff, true)]
    [TestCase(ExceptionStatus.Investigating, ExceptionStatus.Resolved, true)]
    [TestCase(ExceptionStatus.Investigating, ExceptionStatus.Open, true)]
    [TestCase(ExceptionStatus.Resolved, ExceptionStatus.Open, true)]
    [TestCase(ExceptionStatus.WrittenOff, ExceptionStatus.Open, true)]
    [TestCase(ExceptionStatus.Open, ExceptionStatus.Open, false)]
    [TestCase(ExceptionStatus.Resolved, ExceptionStatus.Investigating, false)]
    [TestCase(ExceptionStatus.Resolved, ExceptionStatus.WrittenOff, false)]
    [TestCase(ExceptionStatus.WrittenOff, ExceptionStatus.Resolved, false)]
    public void Transition_matrix(ExceptionStatus from, ExceptionStatus to, bool allowed)
    {
        Assert.That(ExceptionLifecycle.CanTransition(from, to), Is.EqualTo(allowed));
    }

    [TestCase("open", ExceptionStatus.Open)]
    [TestCase("Written_Off", ExceptionStatus.WrittenOff)]
    public void Parses_statuses(string value, ExceptionStatus expected)
    {
        Assert.That(ExceptionLifecycle.TryParseStatus(value, out var status), Is.True);
        Assert.That(status, Is.EqualTo(expected));
        Assert.That(status.ToDbString(), Is.EqualTo(value.ToLowerInvariant()));
    }

    [TestCase("fee_drift", ExceptionType.FeeDrift)]
    [TestCase("orphan_refund", ExceptionType.OrphanRefund)]
    public void Parses_types(string value, ExceptionType expected)
    {
        Assert.That(ExceptionLifecycle.TryParseType(value, out var type), Is.True);
        Assert.That(type, Is.EqualTo(expected));
    }

    [Test]
    public void Rejects_unknown_values()
    {
        Assert.That(ExceptionLifecycle.TryParseStatus("closed", out _), Is.False);
        Assert.That(ExceptionLifecycle.TryParseType("mystery", out _), Is.False);
    }
}
