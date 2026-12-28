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

    /// <summary>Records the start of a push in meta.jobs and returns its job id.</summary>
    public long StartJob(
        string loadTable,
        string objectName,
        string operation,
        string orgAlias,
        string username)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = """
            INSERT INTO meta.jobs
                (load_table, object, operation, org_alias, username, started_at, status)
            VALUES (?, ?, ?, ?, ?, now(), 'running')
            RETURNING job_id
            """;

        foreach (var value in new[] { loadTable, objectName, operation, orgAlias, username })
        {
            command.Parameters.Add(new DuckDBParameter(value));
        }

        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Records how a push ended: finished, stopped or error.</summary>
    public void FinishJob(long jobId, string status, PushCounts counts)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = """
            UPDATE meta.jobs
            SET finished_at = now(), status = ?,
                rows_sent = ?, rows_succeeded = ?, rows_failed = ?
            WHERE job_id = ?
            """;

        command.Parameters.Add(new DuckDBParameter(status));
        command.Parameters.Add(new DuckDBParameter(counts.Sent));
        command.Parameters.Add(new DuckDBParameter(counts.Succeeded));
        command.Parameters.Add(new DuckDBParameter(counts.Failed));
        command.Parameters.Add(new DuckDBParameter(jobId));
        command.ExecuteNonQuery();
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
        var definitions = string.Join(", ", columns.Select(c => $"{Quote(c.Name)} {c.Type}"));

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

                foreach (var value in values)
                {
                    Append(row, value);
                }

                row.EndRow();
                count++;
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
