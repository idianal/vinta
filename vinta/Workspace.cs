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

    public void Dispose() => Connection.Dispose();

    // DuckDB names the other process: "Conflicting lock is held in /usr/bin/duckdb (PID 4574)".
    private static string LockHolder(string message)
    {
        var match = Regex.Match(message, @"held in (.+? \(PID \d+\))");
        return match.Success ? match.Groups[1].Value : "another program";
    }
}
