namespace Hisab.Domain;

public sealed record Order(string ExternalOrderId, Money Amount, string Status, DateTimeOffset PlacedAt);
public sealed record Payment(string Gateway, string GatewayPaymentId, string? ExternalOrderId,
    Money Gross, Money Fee, Money GstOnFee, Money Tds, string Status, DateTimeOffset CapturedAt)
{
    public Money Net => Gross - Fee - GstOnFee - Tds;
}
public sealed record Settlement(string Gateway, string GatewaySettlementId, Money Amount,
    string? Utr, DateOnly ExpectedDate, DateTimeOffset? SettledAt);
public sealed record BankCredit(Money Amount, string? Utr, string Narration, DateTimeOffset CreditedAt);

public enum ExceptionType { MissingSettlement, AmountMismatch, FeeDrift, Duplicate, OrphanRefund, UnmatchedCredit, LateSettlement }
public enum ExceptionStatus { Open, Investigating, Resolved, WrittenOff }

public sealed record MatchException(ExceptionType Type, Money AmountAtStake, string Detail,
    string RelatedRef, string? DedupeKey = null);
public sealed record Match(string Rule, string LeftRef, string RightRef, Money Amount);

public sealed record GatewayConfig(string Gateway, decimal FeePercent, decimal GstPercent,
    decimal TdsPercent, int SettlementLagDays, long TolerancePaise = 100);
