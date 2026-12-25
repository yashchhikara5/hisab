namespace Hisab.Domain;

/// Alert retry policy: exponential backoff, dead-letter after max
/// attempts, manual replay resets the clock. Delivery is at-least-once;
/// receivers dedupe on the Idempotency-Key (the outbox event id).
public static class AlertPolicy
{
    public const int DefaultMaxAttempts = 5;
    public const long DefaultThresholdPaise = 100_000; // ₹1,000 at stake

    public static TimeSpan Backoff(int attempt, int baseSeconds = 30)
    {
        var seconds = baseSeconds * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, 3600));
    }

    public static bool ShouldAlert(long amountAtStakePaise, long thresholdPaise) =>
        amountAtStakePaise >= thresholdPaise;
}
