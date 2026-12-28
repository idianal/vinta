namespace Vinta.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vinta-tests-");

    public void Dispose() => directory.Delete(recursive: true);

    [Fact]
    public void Open_CreatesTheWorkspaceFile()
    {
        using var workspace = Workspace.Open(directory.FullName);

        Assert.True(File.Exists(Path.Combine(directory.FullName, Workspace.FileName)));
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("load")]
    [InlineData("meta")]
    public void Open_CreatesTheSchemas(string schema)
    {
        using var workspace = Workspace.Open(directory.FullName);

        var count = Scalar(workspace,
            $"SELECT count(*) FROM information_schema.schemata WHERE schema_name = '{schema}'");

        Assert.Equal(1L, count);
    }

    [Fact]
    public void Open_CreatesTheJobsTableWithNumberedJobs()
    {
        using var workspace = Workspace.Open(directory.FullName);

        Assert.Equal(1L, InsertJob(workspace));
        Assert.Equal(2L, InsertJob(workspace));
    }

    [Fact]
    public void Open_KeepsExistingData()
    {
        using (var first = Workspace.Open(directory.FullName))
        {
            InsertJob(first);
        }

        using var second = Workspace.Open(directory.FullName);

        Assert.Equal(1L, Scalar(second, "SELECT count(*) FROM meta.jobs"));
        Assert.Equal(2L, InsertJob(second));
    }

    private static readonly (string, string)[] Columns =
    [
        ("Id", "VARCHAR"),
        ("IsActive", "BOOLEAN"),
        ("Employees", "INTEGER"),
        ("Big", "BIGINT"),
        ("Revenue", "DECIMAL(18, 2)"),
        ("Ratio", "DOUBLE"),
        ("Founded", "DATE"),
        ("Opens", "TIME"),
        ("CreatedDate", "TIMESTAMPTZ"),
    ];

    [Fact]
    public async Task ReplaceTable_StoresEveryType()
    {
        using var workspace = Workspace.Open(directory.FullName);

        object?[] row =
        [
            "001000000000001AAA", true, 42, 9_000_000_000L, 1234567890123.45m, 0.5,
            new DateOnly(2026, 12, 17), new TimeOnly(8, 30, 15, 250),
            new DateTimeOffset(2026, 12, 17, 2, 10, 29, TimeSpan.Zero),
        ];

        var count = await workspace.ReplaceTableAsync(
            "raw", "account", Columns, Rows(row), TestContext.Current.CancellationToken);

        Assert.Equal(1L, count);
        Assert.Equal(1L, Scalar(workspace, """
            SELECT count(*) FROM raw.account
            WHERE Id = '001000000000001AAA' AND IsActive AND Employees = 42
              AND Big = 9000000000 AND Revenue = 1234567890123.45 AND Ratio = 0.5
              AND Founded = DATE '2026-12-17' AND Opens = TIME '08:30:15.25'
              AND CreatedDate = TIMESTAMPTZ '2026-12-17 02:10:29+00'
            """));
    }

    [Fact]
    public async Task ReplaceTable_StoresNulls()
    {
        using var workspace = Workspace.Open(directory.FullName);
        var row = new object?[Columns.Length];

        await workspace.ReplaceTableAsync(
            "raw", "account", Columns, Rows(row), TestContext.Current.CancellationToken);

        Assert.Equal(1L, Scalar(workspace,
            "SELECT count(*) FROM raw.account WHERE Id IS NULL AND CreatedDate IS NULL"));
    }

    [Fact]
    public async Task ReplaceTable_ReplacesThePreviousRows()
    {
        using var workspace = Workspace.Open(directory.FullName);

        await Replace(workspace, Rows(["a"], ["b"]));
        await Replace(workspace, Rows(["c"]));

        Assert.Equal("c", Scalar(workspace, "SELECT string_agg(Id) FROM raw.account"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsThePreviousTableWhenReadingFails()
    {
        using var workspace = Workspace.Open(directory.FullName);
        await Replace(workspace, Rows(["a"], ["b"]));

        await Assert.ThrowsAsync<IOException>(() => Replace(workspace, Failing()));

        Assert.Equal("a,b",
            Scalar(workspace, "SELECT string_agg(Id ORDER BY Id) FROM raw.account"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsThePreviousTableWhenCancelled()
    {
        using var workspace = Workspace.Open(directory.FullName);
        await Replace(workspace, Rows(["a"], ["b"]));

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.ReplaceTableAsync(
                "raw", "account", [("Id", "VARCHAR")], Rows(["c"]), cancellation.Token));

        Assert.Equal(2L, Scalar(workspace, "SELECT count(*) FROM raw.account"));
    }

    [Fact]
    public void Jobs_RecordStartAndFinish()
    {
        using var workspace = Workspace.Open(directory.FullName);

        var job = workspace.StartJob("load.contact_insert", "Contact", "insert", "hub", "me");
        Assert.Equal(
            "running", Scalar(workspace, $"SELECT status FROM meta.jobs WHERE job_id = {job}"));

        var counts = new PushCounts { Sent = 3, Succeeded = 2, Failed = 1 };
        workspace.FinishJob(job, "finished", counts);

        Assert.Equal(1L, Scalar(workspace, $"""
            SELECT count(*) FROM meta.jobs
            WHERE job_id = {job} AND status = 'finished' AND finished_at >= started_at
              AND rows_sent = 3 AND rows_succeeded = 2 AND rows_failed = 1
              AND load_table = 'load.contact_insert' AND org_alias = 'hub'
            """));
    }

    [Fact]
    public void Columns_GivesTheColumnsInOrderWhateverTheCase()
    {
        using var workspace = Workspace.Open(directory.FullName);
        Scalar(workspace,
            "CREATE TABLE load.contact_insert (LastName VARCHAR, _source_id VARCHAR)");

        Assert.Equal(["LastName", "_source_id"], workspace.Columns("LOAD", "Contact_Insert"));
    }

    [Fact]
    public void Columns_IsNullForAMissingTableOrAView()
    {
        using var workspace = Workspace.Open(directory.FullName);
        Scalar(workspace, "CREATE VIEW load.recent AS SELECT 1 AS Id");

        Assert.Null(workspace.Columns("load", "contact_insert"));
        Assert.Null(workspace.Columns("load", "recent"));
    }

    [Fact]
    public void CountRows_CountsTheRows()
    {
        using var workspace = Workspace.Open(directory.FullName);
        Scalar(workspace, "CREATE TABLE load.contact_insert AS SELECT range AS Id FROM range(3)");

        Assert.Equal(3L, workspace.CountRows("load", "contact_insert"));
    }

    private static Task<long> Replace(Workspace workspace, IAsyncEnumerable<object?[]> rows) =>
        workspace.ReplaceTableAsync(
            "raw", "account", [("Id", "VARCHAR")], rows, TestContext.Current.CancellationToken);

    private static IAsyncEnumerable<object?[]> Rows(params object?[][] rows) =>
        rows.ToAsyncEnumerable();

    // One row, then the connection drops.
    private static async IAsyncEnumerable<object?[]> Failing()
    {
        yield return ["c"];
        await Task.Yield();
        throw new IOException("Connection reset");
    }

    // Inserts a job with only the required columns and returns its job_id.
    private static object? InsertJob(Workspace workspace) => Scalar(workspace, """
        INSERT INTO meta.jobs
            (load_table, object, operation, org_alias, username, started_at, status)
        VALUES
            ('load.contact_insert', 'Contact', 'insert', 'hub', 'me@example.com', now(), 'running')
        RETURNING job_id
        """);

    private static object? Scalar(Workspace workspace, string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
