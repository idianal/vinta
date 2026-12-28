using System.Text.RegularExpressions;
using DuckDB.NET.Data;

namespace Vinta;

/// <summary>The local DuckDB database: pulled data, load tables and job history.</summary>
internal sealed class Workspace : IDisposable
{
    public const string FileName = "vinta.duckdb";

    // Safe to run on every open: nothing is replaced if it already exists.
    private const string Schema = """
        CREATE SCHEMA IF NOT EXISTS raw;
        CREATE SCHEMA IF NOT EXISTS load;
        CREATE SCHEMA IF NOT EXISTS meta;

        CREATE SEQUENCE IF NOT EXISTS meta.job_ids;

        CREATE TABLE IF NOT EXISTS meta.jobs (
            job_id         BIGINT PRIMARY KEY DEFAULT nextval('meta.job_ids'),
            load_table     VARCHAR NOT NULL,
            object         VARCHAR NOT NULL,
            operation      VARCHAR NOT NULL,
            org_alias      VARCHAR NOT NULL,
            username       VARCHAR NOT NULL,
            started_at     TIMESTAMPTZ NOT NULL,
            finished_at    TIMESTAMPTZ,
            status         VARCHAR NOT NULL,
            rows_sent      BIGINT NOT NULL DEFAULT 0,
            rows_succeeded BIGINT NOT NULL DEFAULT 0,
            rows_failed    BIGINT NOT NULL DEFAULT 0
        );
        """;

    private Workspace(DuckDBConnection connection)
    {
        Connection = connection;
    }

    public DuckDBConnection Connection { get; }

    /// <summary>Opens the workspace in a directory, creating it on first use.</summary>
    public static Workspace Open(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var connection = new DuckDBConnection($"Data Source={path}");

        try
        {
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = Schema;
            command.ExecuteNonQuery();
        }
        catch (DuckDBException e) when (e.Message.Contains("Could not set lock"))
        {
            connection.Dispose();
            var holder = LockHolder(e.Message);
            throw new VintaException($"{path} is in use by {holder}. Close it and try again.");
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        return new Workspace(connection);
    }

    /// <summary>A table's column names in order, or null if there is no such table.</summary>
    public List<string>? Columns(string schema, string table)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = """
            SELECT c.column_name
            FROM duckdb_columns() c
            JOIN duckdb_tables() t ON t.table_oid = c.table_oid
            WHERE t.database_name = current_database()
              AND lower(t.schema_name) = lower(?) AND lower(t.table_name) = lower(?)
            ORDER BY c.column_index
            """;
        command.Parameters.Add(new DuckDBParameter(schema));
        command.Parameters.Add(new DuckDBParameter(table));

        using var reader = command.ExecuteReader();
        var columns = new List<string>();

        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        return columns.Count > 0 ? columns : null;
    }

    /// <summary>Counts a table's rows, or those that match a SQL condition.</summary>
    public long CountRows(string schema, string table, string? condition = null)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {Quote(schema)}.{Quote(table)}";

        if (condition is not null)
        {
            command.CommandText += $" WHERE {condition}";
        }

        return (long)command.ExecuteScalar()!;
    }

    public void AddColumn(string schema, string table, string column, string type)
    {
        var name = $"{Quote(schema)}.{Quote(table)}";
        Execute($"ALTER TABLE {name} ADD COLUMN IF NOT EXISTS {Quote(column)} {type}");
    }

    /// <summary>
    /// Replaces a table with the given rows in one transaction. If anything fails, including
    /// cancellation, the previous table stays as it was.
    /// </summary>
    public async Task<long> ReplaceTableAsync(
        string schema,
        string table,
        IReadOnlyList<(string Name, string Type)> columns,
        IAsyncEnumerable<object?[]> rows,
        CancellationToken cancellation)
    {
        var name = $"{Quote(schema)}.{Quote(table)}";
        var decimals = columns.Select(c => DecimalColumn.From(c.Type)).ToArray();
        var definitions = string.Join(", ", columns.Select((c, i) =>
            $"{Quote(c.Name)} {(decimals[i] is null ? c.Type : DecimalColumn.Wide)}"));

        using var transaction = Connection.BeginTransaction();
        Execute($"DROP TABLE IF EXISTS {name}");
        Execute($"CREATE TABLE {name} ({definitions})");

        long count = 0;

        using (var appender = Connection.CreateAppender(schema, table))
        {
            await foreach (var values in rows.WithCancellation(cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                var row = appender.CreateRow();

                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i] is decimal number)
                    {
                        decimals[i]?.Fit(number);
                    }

                    Append(row, values[i]);
                }

                row.EndRow();
                count++;
            }
        }

        for (var i = 0; i < columns.Count; i++)
        {
            if (decimals[i] is { } column)
            {
                Execute($"ALTER TABLE {name} ALTER {Quote(columns[i].Name)} TYPE {column.Type}");
            }
        }

        transaction.Commit();

        return count;
    }

    public void Dispose() => Connection.Dispose();

    private void Execute(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    // The appender has one method per type, so pick it by the value's type.
    private static void Append(IDuckDBAppenderRow row, object? value)
    {
        _ = value switch
        {
            null => row.AppendNullValue(),
            string v => row.AppendValue(v),
            bool v => row.AppendValue(v),
            int v => row.AppendValue(v),
            long v => row.AppendValue(v),
            decimal v => row.AppendValue(v),
            double v => row.AppendValue(v),
            DateOnly v => row.AppendValue(v),
            TimeOnly v => row.AppendValue(v),
            DateTimeOffset v => row.AppendValue(v),
            _ => throw new ArgumentException($"Cannot store a {value.GetType()}.", nameof(value)),
        };
    }

    // DuckDB names the other process: "Conflicting lock is held in /usr/bin/duckdb (PID 4574)".
    private static string LockHolder(string message)
    {
        var match = Regex.Match(message, @"held in (.+? \(PID \d+\))");
        return match.Success ? match.Groups[1].Value : "another program";
    }
}

/// <summary>
/// A DECIMAL column that keeps every decimal its values have. Salesforce can store more
/// decimals than a field's scale, and DuckDB's appender cuts off any that a column has no
/// room for. So the column takes the rows as DECIMAL(38, 18), then narrows to the field's
/// type, with a larger scale when a value needs one.
/// </summary>
internal sealed partial class DecimalColumn(int integerDigits, int scale)
{
    public const string Wide = "DECIMAL(38, 18)";

    private const int WideScale = 18;

    private int scale = scale;

    public string Type => $"DECIMAL({integerDigits + scale}, {scale})";

    public static DecimalColumn? From(string type) =>
        Pattern().Match(type) is { Success: true } m
            ? new DecimalColumn(
                int.Parse(m.Groups[1].Value) - int.Parse(m.Groups[2].Value),
                int.Parse(m.Groups[2].Value))
            : null;

    // Trailing zeros do not count: 1000.50 needs one decimal.
    public void Fit(decimal value)
    {
        int needed = (value / 1.0000000000000000000000000000m).Scale;
        scale = Math.Max(scale, Math.Min(needed, WideScale));
    }

    [GeneratedRegex(@"^DECIMAL\((\d+), ?(\d+)\)$")]
    private static partial Regex Pattern();
}
