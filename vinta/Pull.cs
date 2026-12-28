namespace Vinta;

/// <summary>Copies a Salesforce object into its raw table.</summary>
internal static class Pull
{
    /// <summary>
    /// Describes and queries an object, then replaces its raw table with the records. If
    /// anything fails, including cancellation, the previous table stays as it was.
    /// </summary>
    public static async Task<PullResult> RunAsync(
        SalesforceApi api,
        Workspace workspace,
        string objectName,
        string? condition,
        CancellationToken cancellation)
    {
        var info = await api.DescribeAsync(objectName, cancellation);

        if (!info.Queryable)
        {
            throw new VintaException($"{info.Name} cannot be queried.");
        }

        // Tables are named in lowercase, as is usual in DuckDB: raw.contact.
        var table = info.Name.ToLowerInvariant();
        var fields = info.PullFields.ToList();
        var columns = fields.Select(f => (f.Name, f.ColumnType)).ToList();
        var total = 0;
        var read = 0;

        var query = info.PullQuery(condition);

        var rows = api.QueryAsync(query, size => total = size, cancellation)
            .Select(record =>
            {
                if (++read % 1000 == 0)
                {
                    Progress.Show($"Pulling {info.Name}: {read:N0} of {total:N0}");
                }

                return fields.Select(f => f.ToValue(record[f.Name])).ToArray();
            });

        try
        {
            var count = await workspace.ReplaceTableAsync(
                "raw", table, columns, rows, cancellation);

            return new PullResult(info.Name, $"raw.{table}", count);
        }
        finally
        {
            Progress.Clear();
        }
    }
}

/// <summary>What a pull wrote: the object as describe spells it, its table, its records.</summary>
internal sealed record PullResult(string Object, string Table, long Records);
