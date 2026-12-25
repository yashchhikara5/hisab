namespace Hisab.Domain;

public static class ExceptionTypes
{
    public static string ToDbString(this ExceptionType type) => type switch
    {
        ExceptionType.MissingSettlement => "missing_settlement",
        ExceptionType.AmountMismatch => "amount_mismatch",
        ExceptionType.FeeDrift => "fee_drift",
        ExceptionType.Duplicate => "duplicate",
        ExceptionType.OrphanRefund => "orphan_refund",
        ExceptionType.UnmatchedCredit => "unmatched_credit",
        ExceptionType.LateSettlement => "late_settlement",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// Stable identity for a system-generated exception, so recomputing
    /// matching after every upload updates the same row instead of piling
    /// up copies — and a resolved exception stays resolved.
    /// 'match' exceptions are owned by the matching run (stale ones are
    /// cleared); 'ingest' exceptions (e.g. duplicate payment in a file)
    /// persist until a human deals with them.
    public static string MatchDedupeKey(MatchException exception) =>
        exception.DedupeKey
        ?? $"system:match:{exception.Type.ToDbString()}:{exception.RelatedRef}";

    public static string MissingSettlementKey(string settlementRef) =>
        $"system:settlement:missing:{settlementRef}";

    public static string LateSettlementKey(string settlementRef) =>
        $"system:settlement:late:{settlementRef}";

    public static string UnmatchedCreditKey(string creditRef) =>
        $"system:bank:unmatched:{creditRef}";

    public static string IngestDuplicateKey(string gateway, string gatewayPaymentId) =>
        $"system:ingest:duplicate:{gateway}:{gatewayPaymentId}";
}
