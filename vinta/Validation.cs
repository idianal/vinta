namespace Vinta;

/// <summary>Checks a load table's columns against an object before a push.</summary>
internal static class Validation
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>Returns what stops the table from being pushed; empty when nothing does.</summary>
    public static List<string> Check(
        ObjectInfo info,
        IReadOnlyList<string> columns,
        string operation)
    {
        var problems = new List<string>();

        // Columns starting with _ stay local; Salesforce field names never start with one.
        var sent = columns.Where(c => !c.StartsWith('_')).ToList();

        var allowed = operation switch
        {
            "insert" => info.Createable,
            "update" => info.Updateable,
            _ => info.Deletable,
        };

        if (!allowed)
        {
            problems.Add($"{info.Name} records cannot be {Past(operation)}");
        }

        if (operation is "update" or "delete" && !sent.Contains("Id", Names))
        {
            problems.Add($"an Id column is needed to {operation} records");
        }

        // A delete sends only the Id, so the other columns do not matter.
        if (operation == "delete")
        {
            return problems;
        }

        var fields = info.Fields.ToDictionary(f => f.Name, Names);

        foreach (var column in sent)
        {
            if (!fields.TryGetValue(column, out var field))
            {
                problems.Add($"{column} is not a field of {info.Name}");
            }
            else if (operation == "insert" && field.Name == "Id")
            {
                problems.Add("Id cannot be set on insert; rename it to _source_id to keep it");
            }
            else if (operation == "update" && field.Name == "Id")
            {
                // The Id names the record to update.
            }
            else if (operation == "insert" ? !field.Createable : !field.Updateable)
            {
                problems.Add($"{field.Name} cannot be written on {operation}");
            }
        }

        if (operation == "insert")
        {
            foreach (var field in info.Fields.Where(f => f.RequiredOnInsert))
            {
                if (!sent.Contains(field.Name, Names))
                {
                    problems.Add($"{field.Name} is required on insert");
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// A table named for one operation, such as load.contact_update, must not be pushed with
    /// another. Names without such an ending are not checked.
    /// </summary>
    public static string? CheckName(string table, string operation)
    {
        string[] operations = ["insert", "update", "delete"];
        var named = operations.FirstOrDefault(
            o => table.EndsWith($"_{o}", StringComparison.OrdinalIgnoreCase));

        return named is not null && named != operation
            ? $"{table} is named for {named}, but --op is {operation}."
            : null;
    }

    private static string Past(string operation) => operation switch
    {
        "insert" => "inserted",
        "update" => "updated",
        _ => "deleted",
    };
}
