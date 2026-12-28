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

        var count = workspace.Scalar(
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

        Assert.Equal(1L, second.Scalar("SELECT count(*) FROM meta.jobs"));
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
        Assert.Equal(1L, workspace.Scalar("""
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

        Assert.Equal(
            1, workspace.CountRows("raw", "account", "Id IS NULL AND CreatedDate IS NULL"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsDecimalsBeyondTheScale()
    {
        using var workspace = Workspace.Open(directory.FullName);

        await workspace.ReplaceTableAsync(
            "raw",
            "account",
            [("Revenue", "DECIMAL(18, 0)")],
            Rows([7.9m], [-1000.5m], [12.345m], [null]),
            TestContext.Current.CancellationToken);

        Assert.Equal("DECIMAL(21,3)", ColumnType(workspace, "Revenue"));
        Assert.Equal(
            "7.900,-1000.500,12.345",
            workspace.Scalar("SELECT string_agg(Revenue::VARCHAR, ',') FROM raw.account"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsIntegerDigitsBeyondThePrecision()
    {
        using var workspace = Workspace.Open(directory.FullName);

        await workspace.ReplaceTableAsync(
            "raw",
            "account",
            [("Revenue", "DECIMAL(5, 2)")],
            Rows([12345.6m], [-1.25m]),
            TestContext.Current.CancellationToken);

        Assert.Equal("DECIMAL(7,2)", ColumnType(workspace, "Revenue"));
        Assert.Equal(
            "12345.60,-1.25",
            workspace.Scalar("SELECT string_agg(Revenue::VARCHAR, ',') FROM raw.account"));
    }

    [Fact]
    public async Task ReplaceTable_CutsOffDecimalsBeyondTheEighteenth()
    {
        using var workspace = Workspace.Open(directory.FullName);

        // Nineteen nines: cut off, not rounded up into a whole digit the column has no room for.
        await workspace.ReplaceTableAsync(
            "raw",
            "account",
            [("Ratio", "DECIMAL(18, 18)")],
            Rows([0.9999999999999999999m]),
            TestContext.Current.CancellationToken);

        Assert.Equal("DECIMAL(18,18)", ColumnType(workspace, "Ratio"));
        Assert.Equal(
            1, workspace.CountRows("raw", "account", "Ratio = 0.999999999999999999"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsTheTypeWhenTheValuesFit()
    {
        using var workspace = Workspace.Open(directory.FullName);

        // Trailing zeros are not decimals a value needs.
        await workspace.ReplaceTableAsync(
            "raw",
            "account",
            [("Revenue", "DECIMAL(18, 1)"), ("Rate", "DECIMAL(5, 2)")],
            Rows([1000.50m, 1.5m], [3m, null]),
            TestContext.Current.CancellationToken);

        Assert.Equal("DECIMAL(18,1)", ColumnType(workspace, "Revenue"));
        Assert.Equal("DECIMAL(5,2)", ColumnType(workspace, "Rate"));
    }

    [Fact]
    public async Task ReplaceTable_ReplacesThePreviousRows()
    {
        using var workspace = Workspace.Open(directory.FullName);

        await Replace(workspace, Rows(["a"], ["b"]));
        await Replace(workspace, Rows(["c"]));

        Assert.Equal("c", workspace.Scalar("SELECT string_agg(Id) FROM raw.account"));
    }

    [Fact]
    public async Task ReplaceTable_KeepsThePreviousTableWhenReadingFails()
    {
        using var workspace = Workspace.Open(directory.FullName);
        await Replace(workspace, Rows(["a"], ["b"]));

        await Assert.ThrowsAsync<IOException>(() => Replace(workspace, Failing()));

        Assert.Equal("a,b",
            workspace.Scalar("SELECT string_agg(Id ORDER BY Id) FROM raw.account"));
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

        Assert.Equal(2L, workspace.Scalar("SELECT count(*) FROM raw.account"));
    }

    [Fact]
    public void Columns_GivesTheColumnsInOrderWhateverTheCase()
    {
        using var workspace = Workspace.Open(directory.FullName);
        workspace.Scalar("CREATE TABLE load.contact_insert (LastName VARCHAR, _source_id VARCHAR)");

        Assert.Equal(["LastName", "_source_id"], workspace.Columns("LOAD", "Contact_Insert"));
    }

    [Fact]
    public void Columns_IsNullForAMissingTableOrAView()
    {
        using var workspace = Workspace.Open(directory.FullName);
        workspace.Scalar("CREATE VIEW load.recent AS SELECT 1 AS Id");

        Assert.Null(workspace.Columns("load", "contact_insert"));
        Assert.Null(workspace.Columns("load", "recent"));
    }

    [Fact]
    public void CountRows_CountsTheRows()
    {
        using var workspace = Workspace.Open(directory.FullName);
        workspace.Scalar("CREATE TABLE load.contact_insert AS SELECT range AS Id FROM range(3)");

        Assert.Equal(3L, workspace.CountRows("load", "contact_insert"));
    }

    private static object? ColumnType(Workspace workspace, string column) =>
        workspace.Scalar($"""
            SELECT data_type FROM duckdb_columns()
            WHERE table_name = 'account' AND column_name = '{column}'
            """);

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
    private static object? InsertJob(Workspace workspace) => workspace.Scalar("""
        INSERT INTO meta.jobs
            (load_table, object, operation, org_alias, username, started_at, status)
        VALUES
            ('load.contact_insert', 'Contact', 'insert', 'hub', 'me@example.com', now(), 'running')
        RETURNING job_id
        """);
}
