using System.Text.Json;

namespace Vinta;

/// <summary>What Salesforce's describe says about an object.</summary>
internal sealed record ObjectInfo(
    string Name,
    bool Queryable,
    IReadOnlyList<FieldInfo> Fields,
    bool Createable = false,
    bool Updateable = false,
    bool Deletable = false)
{
    // Compound fields repeat their component fields, which are pulled instead.
    // Query results give base64 fields as links to the content, not the content.
    private static readonly string[] SkippedTypes = ["address", "location", "base64"];

    /// <summary>The fields a pull queries, in describe order.</summary>
    public IEnumerable<FieldInfo> PullFields =>
        Fields.Where(f => !SkippedTypes.Contains(f.Type));

    /// <summary>The SOQL of a pull, limited by an optional condition.</summary>
    public string PullQuery(string? where)
    {
        var soql = $"SELECT {string.Join(", ", PullFields.Select(f => f.Name))} FROM {Name}";

        return where is null ? soql : $"{soql} WHERE {where}";
    }

    /// <summary>Reads the JSON of /sobjects/{name}/describe.</summary>
    public static ObjectInfo Read(string json)
    {
        try
        {
            var info = JsonSerializer.Deserialize<ObjectInfo>(
                json, JsonSerializerOptions.Web);

            if (info is { Name: not null, Fields: not null })
            {
                return info;
            }
        }
        catch (JsonException)
        {
        }

        throw new VintaException("Could not read Salesforce's describe reply.");
    }
}
