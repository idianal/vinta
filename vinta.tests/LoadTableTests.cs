namespace Vinta.Tests;

public sealed class LoadTableTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vinta-tests-");
    private readonly Workspace workspace;

    public LoadTableTests()
    {
        workspace = Workspace.Open(directory.FullName);
        Execute("""
            CREATE TABLE load.contact AS SELECT range AS _source_id, 'Lovelace' AS LastName
            FROM range(10)
            """);
    }

    public void Dispose()
    {
        workspace.Dispose();
        directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData("load.contact", "load", "contact")]
    [InlineData("LOAD.Contact", "LOAD", "Contact")]
    public void Find_SplitsSchemaAndTable(string name, string schema, string table)
    {
        var load = LoadTable.Find(workspace, name);

        Assert.Equal((name, schema, table), (load.Name, load.Schema, load.Table));
        Assert.Equal(["_source_id", "LastName"], load.Columns);
    }

    [Fact]
    public void Find_LooksInMainWithoutASchema()
    {
        Execute("CREATE TABLE main.account (Name VARCHAR)");

        Assert.Equal("main", LoadTable.Find(workspace, "account").Schema);
    }

    [Fact]
    public void Find_ExplainsAMissingTable()
    {
        var error = Assert.Throws<VintaException>(() => LoadTable.Find(workspace, "load.acount"));

        Assert.Equal("The workspace has no table load.acount.", error.Message);
    }

    [Fact]
    public void BeforeTheFirstPush_EveryRowIsToSend()
    {
        var load = LoadTable.Find(workspace, "load.contact");

        Assert.False(load.HasResults);
        Assert.Equal(10, load.CountToSend("insert"));
        Assert.Equal(0, load.CountWithStatus(LoadTable.Sending));
    }

    [Fact]
    public void AddResultColumns_AddsThemOnceAndKeepsTheRows()
    {
        var load = LoadTable.Find(workspace, "load.contact");

        load.AddResultColumns();
        load.AddResultColumns();

        Assert.True(load.HasResults);
        Assert.Equal(
            ["_source_id", "LastName", "_vinta_id", "_vinta_status", "_vinta_error",
                "_vinta_job_id"],
            load.Columns);
        Assert.Equal(10, load.CountToSend("insert"));
    }

    [Theory]
    [InlineData("insert", 6)]
    [InlineData("update", 8)]
    [InlineData("delete", 8)]
    public void CountToSend_SkipsSucceededRowsAndSendingRowsOfAnInsert(string op, long expected)
    {
        var load = WithStatuses();

        Assert.Equal(expected, load.CountToSend(op));
    }

    [Fact]
    public void CountWithStatus_CountsEachStatus()
    {
        var load = WithStatuses();

        Assert.Equal(2, load.CountWithStatus(LoadTable.Succeeded));
        Assert.Equal(2, load.CountWithStatus(LoadTable.Failed));
        Assert.Equal(2, load.CountWithStatus(LoadTable.Sending));
    }

    [Fact]
    public void ReadBatch_GivesValuesInSalesforceFormats()
    {
        Execute("""
            CREATE TABLE load.typed AS SELECT
                'Ada' AS name, true AS active, 42 AS count, 12.50::DECIMAL(18, 2) AS revenue,
                DATE '2026-12-17' AS day, TIME '08:30:15.25' AS opens,
                TIMESTAMPTZ '2026-12-17 02:10:29.5+00' AS seen, NULL::VARCHAR AS empty
            """);
        var load = LoadTable.Find(workspace, "load.typed");
        load.AddResultColumns();
        string[] fields = ["Name", "Active", "Count", "Revenue", "Day", "Opens", "Seen", "Empty"];

        var row = Assert.Single(load.ReadBatch(
            "insert", load.Columns.Take(8).Zip(fields).ToList(), afterRowId: -1, size: 200));

        Assert.Equal(
            "{\"Name\":\"Ada\",\"Active\":true,\"Count\":42,\"Revenue\":12.50," +
            "\"Day\":\"2026-12-17\",\"Opens\":\"08:30:15.250Z\"," +
            "\"Seen\":\"2026-12-17T02:10:29.500Z\",\"Empty\":null}",
            row.Record.ToJsonString());
    }

    [Fact]
    public void ReadBatch_ExplainsAColumnItCannotSend()
    {
        Execute("CREATE TABLE load.listed AS SELECT [1, 2] AS Tags");
        var load = LoadTable.Find(workspace, "load.listed");
        load.AddResultColumns();

        var error = Assert.Throws<VintaException>(
            () => load.ReadBatch("insert", [("Tags", "Tags")], afterRowId: -1, size: 200));

        Assert.StartsWith("Column Tags holds", error.Message);
    }

    // Rows 0-1 succeeded, 2-3 failed, 4-5 sending, 6-9 never sent.
    private LoadTable WithStatuses()
    {
        var load = LoadTable.Find(workspace, "load.contact");
        load.AddResultColumns();

        Execute("""
            UPDATE load.contact SET _vinta_status = CASE
                WHEN _source_id < 2 THEN 'succeeded'
                WHEN _source_id < 4 THEN 'failed'
                WHEN _source_id < 6 THEN 'sending'
            END
            """);

        return load;
    }

    private void Execute(string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
