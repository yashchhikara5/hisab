namespace Hisab.Domain;

/// Exception lifecycle: open -> investigating -> resolved / written_off,
/// with reopen back to open. Every transition is audited in
/// exception_events; writing money off always requires a reason.
public static class ExceptionLifecycle
{
    public static string ToDbString(this ExceptionStatus status) => status switch
    {
        ExceptionStatus.Open => "open",
        ExceptionStatus.Investigating => "investigating",
        ExceptionStatus.Resolved => "resolved",
        ExceptionStatus.WrittenOff => "written_off",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static bool TryParseStatus(string? value, out ExceptionStatus status)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "open": status = ExceptionStatus.Open; return true;
            case "investigating": status = ExceptionStatus.Investigating; return true;
            case "resolved": status = ExceptionStatus.Resolved; return true;
            case "written_off": status = ExceptionStatus.WrittenOff; return true;
            default: status = default; return false;
        }
    }

    public static bool TryParseType(string? value, out ExceptionType type)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "missing_settlement": type = ExceptionType.MissingSettlement; return true;
            case "amount_mismatch": type = ExceptionType.AmountMismatch; return true;
            case "fee_drift": type = ExceptionType.FeeDrift; return true;
            case "duplicate": type = ExceptionType.Duplicate; return true;
            case "orphan_refund": type = ExceptionType.OrphanRefund; return true;
            case "unmatched_credit": type = ExceptionType.UnmatchedCredit; return true;
            case "late_settlement": type = ExceptionType.LateSettlement; return true;
            default: type = default; return false;
        }
    }

    public static bool IsTerminal(this ExceptionStatus status) =>
        status is ExceptionStatus.Resolved or ExceptionStatus.WrittenOff;

    public static bool CanTransition(ExceptionStatus from, ExceptionStatus to) =>
        (from, to) switch
        {
            (ExceptionStatus.Open, ExceptionStatus.Investigating) => true,
            (ExceptionStatus.Open, ExceptionStatus.Resolved) => true,
            (ExceptionStatus.Open, ExceptionStatus.WrittenOff) => true,
            (ExceptionStatus.Investigating, ExceptionStatus.Open) => true,
            (ExceptionStatus.Investigating, ExceptionStatus.Resolved) => true,
            (ExceptionStatus.Investigating, ExceptionStatus.WrittenOff) => true,
            (ExceptionStatus.Resolved, ExceptionStatus.Open) => true,
            (ExceptionStatus.WrittenOff, ExceptionStatus.Open) => true,
            _ => false
        };
}
