namespace Hisab.Domain;

/// The three ingestion sources. Stored as snake_case text in
/// source_files.source_type (see db/migrations/0001_init.sql).
public enum SourceType { GatewaySettlement, BankStatement, Orders }

public static class SourceTypes
{
    public static string ToDbString(this SourceType type) => type switch
    {
        SourceType.GatewaySettlement => "gateway_settlement",
        SourceType.BankStatement => "bank_statement",
        SourceType.Orders => "orders",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public static bool TryParse(string? value, out SourceType type)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "gateway_settlement": type = SourceType.GatewaySettlement; return true;
            case "bank_statement": type = SourceType.BankStatement; return true;
            case "orders": type = SourceType.Orders; return true;
            default: type = default; return false;
        }
    }

    /// Gateways Hisab knows settlement formats for. Razorpay first;
    /// the rest are accepted at upload and parsed as formats land.
    public static readonly IReadOnlySet<string> KnownGateways =
        new HashSet<string> { "razorpay", "stripe", "cashfree", "payu" };
}
