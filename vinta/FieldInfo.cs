using System.Globalization;
using System.Text.Json.Nodes;

namespace Vinta;

/// <summary>What Salesforce's describe says about a field, and how it is stored.</summary>
internal sealed record FieldInfo(
    string Name,
    string Type,
    int Precision = 0,
    int Scale = 0,
    bool Createable = false,
    bool Updateable = false,
    bool Nillable = true,
    bool DefaultedOnCreate = false)
{
    /// <summary>Whether an insert must give the field a value.</summary>
    public bool RequiredOnInsert => Createable && !Nillable && !DefaultedOnCreate;

    /// <summary>The DuckDB type of the field's column.</summary>
    public string ColumnType => Type switch
    {
        "boolean" => "BOOLEAN",
        "int" => "INTEGER",
        "long" => "BIGINT",
        "double" or "currency" or "percent" =>
            Precision is > 0 and <= 18 ? $"DECIMAL({Precision}, {Scale})" : "DOUBLE",
        "date" => "DATE",
        "datetime" => "TIMESTAMPTZ",
        "time" => "TIME",
        _ => "VARCHAR",
    };

    /// <summary>Turns a value from a query result into the .NET value of its column.</summary>
    public object? ToValue(JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }

        return ColumnType switch
        {
            "BOOLEAN" => value.GetValue<bool>(),
            "INTEGER" => value.GetValue<int>(),
            "BIGINT" => value.GetValue<long>(),
            "DOUBLE" => value.GetValue<double>(),

            // Salesforce sends dates and times as text, always in UTC.
            "DATE" => DateOnly.ParseExact(Text(value), "yyyy-MM-dd", Invariant),
            "TIMESTAMPTZ" => DateTimeOffset.ParseExact(
                Text(value), "yyyy-MM-dd'T'HH:mm:ss.fffzzz", Invariant),
            "TIME" => TimeOnly.ParseExact(Text(value), "HH:mm:ss.fff'Z'", Invariant),

            // anyType fields, such as a history's old and new values, may hold any JSON value.
            "VARCHAR" => value is JsonValue text && text.TryGetValue(out string? s)
                ? s
                : value.ToJsonString(),

            _ => value.GetValue<decimal>(),
        };
    }

    private static CultureInfo Invariant => CultureInfo.InvariantCulture;

    private static string Text(JsonNode value) => value.GetValue<string>();
}
