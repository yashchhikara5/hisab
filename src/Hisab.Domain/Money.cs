namespace Hisab.Domain;

/// Money is integer paise. Never float, never decimal in matching logic (ADR 0001).
public readonly record struct Money(long Paise, string Currency = "INR")
{
    public static Money FromRupees(decimal rupees, string currency = "INR") =>
        new((long)Math.Round(rupees * 100m, MidpointRounding.AwayFromZero), currency);
    public decimal Rupees => Paise / 100m;
    public static Money operator +(Money a, Money b) => new(a.Paise + b.Paise, a.Currency);
    public static Money operator -(Money a, Money b) => new(a.Paise - b.Paise, a.Currency);
    public Money Abs() => new(Math.Abs(Paise), Currency);
}
