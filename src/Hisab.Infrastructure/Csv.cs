using System.Runtime.CompilerServices;
using Hisab.Domain;

namespace Hisab.Infrastructure;

/// Streaming CSV reading: rows are yielded one at a time, the file is never
/// loaded into memory. Handles quoted fields containing commas.
public static class Csv
{
    public static async IAsyncEnumerable<Dictionary<string, string>> ReadAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(stream);
        var header = await reader.ReadLineAsync(ct) ?? throw new InvalidDataException("Empty CSV");
        var columns = Split(header);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var values = Split(line);
            yield return columns.Zip(values).ToDictionary(z => z.First.Trim(), z => z.Second.Trim());
        }
    }
    internal static List<string> Split(string line)
    {
        var result = new List<string>(); var current = new System.Text.StringBuilder(); var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') quoted = !quoted;
            else if (ch == ',' && !quoted) { result.Add(current.ToString()); current.Clear(); }
            else current.Append(ch);
        }
        result.Add(current.ToString()); return result;
    }
    internal static Money Rupees(Dictionary<string, string> row, string key) =>
        Money.FromRupees(decimal.Parse(row[key], System.Globalization.CultureInfo.InvariantCulture));
}

public static class Parsers
{
    internal static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal
            | System.Globalization.DateTimeStyles.AdjustToUniversal);

    /// Razorpay settlement report rows -> payments.
    public static async IAsyncEnumerable<Payment> RazorpaySettlementsAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var r in Csv.ReadAsync(stream, ct))
            yield return new Payment("razorpay", r["payment_id"], r.GetValueOrDefault("order_id"),
                Csv.Rupees(r, "amount"), Csv.Rupees(r, "fee"), Csv.Rupees(r, "gst"), Csv.Rupees(r, "tds"),
                r.GetValueOrDefault("status", "captured"),
                ParseUtc(r["created_at"]));
    }
    public static async IAsyncEnumerable<Order> OrdersAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var r in Csv.ReadAsync(stream, ct))
            yield return new Order(r["order_id"], Csv.Rupees(r, "amount"),
                r.GetValueOrDefault("status", "paid"),
                ParseUtc(r["placed_at"]));
    }
    /// Generic bank statement with a saved column mapping (bank formats vary wildly).
    public static async IAsyncEnumerable<BankCredit> BankStatementAsync(
        Stream stream, IReadOnlyDictionary<string, string> columnMap,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var r in Csv.ReadAsync(stream, ct))
        {
            var credit = r[columnMap["credit"]];
            if (string.IsNullOrWhiteSpace(credit)) continue;
            yield return new BankCredit(Money.FromRupees(decimal.Parse(credit,
                    System.Globalization.CultureInfo.InvariantCulture)),
                r.GetValueOrDefault(columnMap["utr"]), r[columnMap["narration"]],
                ParseUtc(r[columnMap["date"]]));
        }
    }
}
