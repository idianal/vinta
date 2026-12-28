namespace Vinta.Tests;

public sealed class LoadTableTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vinta-tests-");
    private readonly Workspace workspace;

    public LoadTableTests()
    {
        workspace = Workspace.Open(directory.FullName);
        Execute("""
            CREATE TABLE load.Contact AS SELECT range AS _source_id, 'Lovelace' AS LastName
            FROM range(10)
            """);
    }

    public void Dispose()
    {
        workspace.Dispose();
        directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData("load.Contact", "load", "Contact")]
    [InlineData("LOAD.contact", "LOAD", "contact")]
    public void Find_SplitsSchemaAndTable(string name, string schema, string table)
    {
        var load = LoadTable.Find(workspace, name);

        Assert.Equal((name, schema, table), (load.Name, load.Schema, load.Table));
        Assert.Equal(["_source_id", "LastName"], load.Columns);
    }

    [Fact]
    public void Find_LooksInMainWithoutASchema()
    {
        Execute("CREATE TABLE main.Account (Name VARCHAR)");

        Assert.Equal("main", LoadTable.Find(workspace, "Account").Schema);
    }

    [Fact]
    public void Find_ExplainsAMissingTable()
    {
        var error = Assert.Throws<VintaException>(() => LoadTable.Find(workspace, "load.Acount"));

        Assert.Equal("The workspace has no table load.Acount.", error.Message);
    }

    [Fact]
    public void BeforeTheFirstPush_EveryRowIsToSend()
    {
        var load = LoadTable.Find(workspace, "load.Contact");

        Assert.False(load.HasResults);
        Assert.Equal(10, load.CountToSend("insert"));
        Assert.Equal(0, load.CountWithStatus(LoadTable.Sending));
    }

    [Fact]
    public void AddResultColumns_AddsThemOnceAndKeepsTheRows()
    {
        var load = LoadTable.Find(workspace, "load.Contact");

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

    // Rows 0-1 succeeded, 2-3 failed, 4-5 sending, 6-9 never sent.
    private LoadTable WithStatuses()
    {
        var load = LoadTable.Find(workspace, "load.Contact");
        load.AddResultColumns();

        Execute("""
            UPDATE load.Contact SET _vinta_status = CASE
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
