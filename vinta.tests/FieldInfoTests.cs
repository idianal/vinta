using System.Text.Json.Nodes;

namespace Vinta.Tests;

public sealed class FieldInfoTests
{
    [Theory]
    [InlineData("id", 0, 0, "VARCHAR")]
    [InlineData("reference", 0, 0, "VARCHAR")]
    [InlineData("string", 0, 0, "VARCHAR")]
    [InlineData("multipicklist", 0, 0, "VARCHAR")]
    [InlineData("anyType", 0, 0, "VARCHAR")]
    [InlineData("a type added later", 0, 0, "VARCHAR")]
    [InlineData("boolean", 0, 0, "BOOLEAN")]
    [InlineData("int", 0, 0, "INTEGER")]
    [InlineData("long", 0, 0, "BIGINT")]
    [InlineData("currency", 18, 2, "DECIMAL(18, 2)")]
    [InlineData("double", 18, 15, "DECIMAL(18, 15)")]
    [InlineData("percent", 3, 0, "DECIMAL(3, 0)")]
    [InlineData("double", 0, 0, "DOUBLE")]
    [InlineData("double", 30, 2, "DOUBLE")]
    [InlineData("date", 0, 0, "DATE")]
    [InlineData("datetime", 0, 0, "TIMESTAMPTZ")]
    [InlineData("time", 0, 0, "TIME")]
    public void ColumnType_FollowsTheSalesforceType(
        string type,
        int precision,
        int scale,
        string expected)
    {
        Assert.Equal(expected, new FieldInfo("Field", type, precision, scale).ColumnType);
    }

    [Fact]
    public void ToValue_KeepsNull()
    {
        Assert.Null(new FieldInfo("AnnualRevenue", "currency", 18, 2).ToValue(null));
    }

    [Fact]
    public void ToValue_ReadsText()
    {
        Assert.Equal("Acme", Value("string", "\"Acme\""));
        Assert.Equal("A;B", Value("multipicklist", "\"A;B\""));
    }

    [Fact]
    public void ToValue_ReadsBooleansAndIntegers()
    {
        Assert.Equal(true, Value("boolean", "true"));
        Assert.Equal(42, Value("int", "42"));
        Assert.Equal(9_000_000_000L, Value("long", "9000000000"));
    }

    [Fact]
    public void ToValue_ReadsDecimalsExactly()
    {
        var revenue = new FieldInfo("AnnualRevenue", "currency", 18, 2);

        Assert.Equal(1234567890123.45m, revenue.ToValue(JsonNode.Parse("1234567890123.45")));
        Assert.Equal(10000000m, revenue.ToValue(JsonNode.Parse("1.0E7")));
    }

    [Fact]
    public void ToValue_ReadsDoublesWithoutPrecision()
    {
        Assert.Equal(0.5, Value("double", "0.5"));
    }

    [Fact]
    public void ToValue_ReadsDatesAndTimesInSalesforceFormat()
    {
        Assert.Equal(new DateOnly(2026, 12, 17), Value("date", "\"2026-12-17\""));
        Assert.Equal(new TimeOnly(8, 30, 15, 250), Value("time", "\"08:30:15.250Z\""));
        Assert.Equal(
            new DateTimeOffset(2026, 12, 17, 2, 10, 29, TimeSpan.Zero),
            Value("datetime", "\"2026-12-17T02:10:29.000+0000\""));
    }

    [Fact]
    public void ToValue_KeepsAnyOtherJsonAsText()
    {
        Assert.Equal("Closed Won", Value("anyType", "\"Closed Won\""));
        Assert.Equal("12.5", Value("anyType", "12.5"));
        Assert.Equal("true", Value("anyType", "true"));
    }

    private static object? Value(string type, string json) =>
        new FieldInfo("Field", type).ToValue(JsonNode.Parse(json));
}
