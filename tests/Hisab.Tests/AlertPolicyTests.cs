using Hisab.Domain;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class AlertPolicyTests
{
    [TestCase(1, 30)]
    [TestCase(2, 60)]
    [TestCase(3, 120)]
    [TestCase(4, 240)]
    [TestCase(20, 3600)] // capped at 1h
    public void Backoff_doubles_and_caps(int attempt, int expectedSeconds)
    {
        Assert.That(AlertPolicy.Backoff(attempt).TotalSeconds, Is.EqualTo(expectedSeconds));
    }

    [Test]
    public void Threshold_gates_small_exceptions()
    {
        Assert.That(AlertPolicy.ShouldAlert(1475, AlertPolicy.DefaultThresholdPaise), Is.False);
        Assert.That(AlertPolicy.ShouldAlert(129900, AlertPolicy.DefaultThresholdPaise), Is.True);
    }
}
