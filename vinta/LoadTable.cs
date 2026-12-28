using System.Globalization;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;

namespace Vinta;

/// <summary>A table in the workspace that a push sends, and that holds its results.</summary>
internal sealed class LoadTable
{
    public const string Sending = "sending";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    private static readonly (string Name, string Type)[] ResultColumns =
    [
        ("_vinta_id", "VARCHAR"),
        ("_vinta_status", "VARCHAR"),
        ("_vinta_error", "VARCHAR"),
        ("_vinta_job_id", "BIGINT"),
    ];

    private readonly Workspace workspace;

    private LoadTable(Workspace workspace, string name, string schema, string table)
    {
        this.workspace = workspace;
        Name = name;
        Schema = schema;
        Table = table;
        Columns = workspace.Columns(schema, table)
            ?? throw new VintaException($"The workspace has no table {name}.");
    }

    /// <summary>The name as the user gave it, such as load.Contact.</summary>
    public string Name { get; }

    public string Schema { get; }

    public string Table { get; }

    public IReadOnlyList<string> Columns { get; private set; }

    /// <summary>Whether an earlier push added the result columns.</summary>
    public bool HasResults => HasColumn("_vinta_status");

    /// <summary>Finds a table such as load.Contact; a name without a schema is in main.</summary>
    public static LoadTable Find(Workspace workspace, string name)
    {
        var dot = name.IndexOf('.');
        var (schema, table) = dot < 0 ? ("main", name) : (name[..dot], name[(dot + 1)..]);

        return new LoadTable(workspace, name, schema, table);
    }

    /// <summary>
    /// The rows a push sends: those never sent, and those that failed. Update and delete also
    /// resend rows left sending by an interrupted push, which is harmless for them.
    /// </summary>
    public static string ToSend(string operation) => operation == "insert"
        ? $"_vinta_status IS NULL OR _vinta_status = '{Failed}'"
        : $"_vinta_status IS NULL OR _vinta_status IN ('{Failed}', '{Sending}')";

    public void AddResultColumns()
    {
        foreach (var (column, type) in ResultColumns)
        {
            workspace.AddColumn(Schema, Table, column, type);
        }

        Columns = workspace.Columns(Schema, Table)!;
    }

    // Before the first push there are no result columns: every row is still to send.

    public long CountToSend(string operation) => HasResults
        ? workspace.CountRows(Schema, Table, ToSend(operation))
        : workspace.CountRows(Schema, Table);

    public long CountWithStatus(string status) => HasResults
        ? workspace.CountRows(Schema, Table, $"_vinta_status = '{status}'")
        : 0;

    /// <summary>
    /// Reads the next rows to send after a rowid, in rowid order, as Salesforce records.
    /// Each sent column is named after its field, as describe spells it.
    /// </summary>
    public List<PushRow> ReadBatch(
        string operation,
        IReadOnlyList<(string Column, string Field)> sent,
        long afterRowId,
        int size)
    {
        using var command = workspace.Connection.CreateCommand();
        var columns = string.Join(", ", sent.Select(c => Workspace.Quote(c.Column)));
        command.CommandText = $"""
            SELECT rowid, {columns} FROM {QualifiedName}
            WHERE rowid > {afterRowId} AND ({ToSend(operation)})
            ORDER BY rowid LIMIT {size}
            """;

        using var reader = command.ExecuteReader();
        var rows = new List<PushRow>();

        while (reader.Read())
        {
            var record = new JsonObject();

            for (var i = 0; i < sent.Count; i++)
            {
                record[sent[i].Field] = ToJson(reader.GetValue(i + 1), sent[i].Column);
            }

            rows.Add(new PushRow(reader.GetInt64(0), record));
        }

        return rows;
    }

    public void MarkSending(IEnumerable<long> rowIds, long jobId)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {QualifiedName} SET _vinta_status = '{Sending}', _vinta_job_id = {jobId}
            WHERE rowid IN ({string.Join(", ", rowIds)})
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>The rows a job sent, and how many of them succeeded or failed.</summary>
    public PushCounts JobCounts(long jobId)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                count(*),
                count(*) FILTER (WHERE _vinta_status = '{Succeeded}'),
                count(*) FILTER (WHERE _vinta_status = '{Failed}')
            FROM {QualifiedName}
            WHERE _vinta_job_id = {jobId}
            """;

        using var reader = command.ExecuteReader();
        reader.Read();

        return new PushCounts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>
    /// The latest push that left results of another operation in the table, if any: a table
    /// serves one operation, because its results describe its last push. A push with no job
    /// in this workspace, such as one copied from another workspace, comes first, as a push
    /// of unknown operation.
    /// </summary>
    public EarlierPush? EarlierPush(string operation)
    {
        if (!HasResults)
        {
            return null;
        }

        // Without job ids, results cannot be traced to any job.
        var jobs = HasColumn("_vinta_job_id")
            ? "LEFT JOIN meta.jobs j ON j.job_id = TRY_CAST(t._vinta_job_id AS BIGINT)"
            : "LEFT JOIN meta.jobs j ON false";

        using var command = workspace.Connection.CreateCommand();
        command.CommandText = $"""
            SELECT j.job_id, j.operation
            FROM {QualifiedName} t {jobs}
            WHERE t._vinta_status IS NOT NULL AND (j.job_id IS NULL OR j.operation <> ?)
            ORDER BY j.job_id DESC NULLS FIRST
            LIMIT 1
            """;
        command.Parameters.Add(new DuckDBParameter(operation));

        using var reader = command.ExecuteReader();

        if (!reader.Read())
        {
            return null;
        }

        return reader.IsDBNull(0)
            ? new EarlierPush(null, null)
            : new EarlierPush(reader.GetInt64(0), reader.GetString(1));
    }

    /// <summary>Writes the results of one request in one transaction.</summary>
    public void WriteResults(IEnumerable<RowResult> results)
    {
        using var transaction = workspace.Connection.BeginTransaction();
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {QualifiedName}
            SET _vinta_status = ?, _vinta_id = coalesce(?, _vinta_id), _vinta_error = ?
            WHERE rowid = ?
            """;

        // A row whose result has no Id keeps the Id it had.
        foreach (var result in results)
        {
            command.Parameters.Clear();
            command.Parameters.Add(new DuckDBParameter(result.Status));
            command.Parameters.Add(new DuckDBParameter((object?)result.Id ?? DBNull.Value));
            command.Parameters.Add(new DuckDBParameter((object?)result.Error ?? DBNull.Value));
            command.Parameters.Add(new DuckDBParameter(result.RowId));
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private bool HasColumn(string name) =>
        Columns.Contains(name, StringComparer.OrdinalIgnoreCase);

    private string QualifiedName => $"{Workspace.Quote(Schema)}.{Workspace.Quote(Table)}";

    // Values in the text formats Salesforce expects. Timestamps without a zone count as UTC.
    private static JsonNode? ToJson(object value, string column) => value switch
    {
        DBNull => null,
        string v => JsonValue.Create(v),
        bool v => JsonValue.Create(v),
        int v => JsonValue.Create(v),
        long v => JsonValue.Create(v),
        short v => JsonValue.Create(v),
        decimal v => JsonValue.Create(v),
        double v => JsonValue.Create(v),
        float v => JsonValue.Create(v),
        DateOnly v => JsonValue.Create(v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly v => JsonValue.Create(
            v.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z"),
        DateTime v => JsonValue.Create(
            v.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
        _ => throw new VintaException(
            $"Column {column} holds {value.GetType().Name} values, which vinta cannot send. " +
            "Cast it to a plain type in SQL, such as VARCHAR."),
    };
}

/// <summary>A row to send: where it is, and the record made from it.</summary>
internal sealed record PushRow(long RowId, JsonObject Record);

/// <summary>What to write back into a row after its request.</summary>
internal sealed record RowResult(long RowId, string Status, string? Id, string? Error);

/// <summary>A push that left results in a table, with nulls when its job is unknown.</summary>
internal sealed record EarlierPush(long? JobId, string? Operation);
