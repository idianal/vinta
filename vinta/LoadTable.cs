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
    public bool HasResults => Columns.Contains("_vinta_status", StringComparer.OrdinalIgnoreCase);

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
}
