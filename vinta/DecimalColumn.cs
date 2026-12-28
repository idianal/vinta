using System.Globalization;
using System.Text.RegularExpressions;

namespace Vinta;

/// <summary>
/// A DECIMAL column that keeps every value whole. Through the API, Salesforce can store more
/// digits than a field's length and decimal places allow, and DuckDB's appender cuts off
/// decimals that a column has no room for. So the column takes the rows as DECIMAL(38, 18),
/// then narrows to the field's type, widened where a value needs more digits on either side
/// of the point. Field precision is at most 18, so the result never passes 38.
/// </summary>
internal sealed partial class DecimalColumn(int integerDigits, int scale)
{
    public const string Wide = "DECIMAL(38, 18)";

    private const int WideScale = 18;

    private int integerDigits = integerDigits;
    private int scale = scale;

    public string Type => $"DECIMAL({integerDigits + scale}, {scale})";

    public static DecimalColumn? From(string type) =>
        Pattern().Match(type) is { Success: true } m
            ? new DecimalColumn(
                int.Parse(m.Groups[1].Value) - int.Parse(m.Groups[2].Value),
                int.Parse(m.Groups[2].Value))
            : null;

    public void Fit(decimal value)
    {
        // Trailing zeros do not count: 1000.50 needs one decimal.
        int decimals = (value / 1.0000000000000000000000000000m).Scale;
        scale = Math.Max(scale, Math.Min(decimals, WideScale));

        var whole = Math.Truncate(Math.Abs(value));
        var digits = whole == 0 ? 0 : whole.ToString(CultureInfo.InvariantCulture).Length;
        integerDigits = Math.Max(integerDigits, digits);
    }

    [GeneratedRegex(@"^DECIMAL\((\d+), ?(\d+)\)$")]
    private static partial Regex Pattern();
}
