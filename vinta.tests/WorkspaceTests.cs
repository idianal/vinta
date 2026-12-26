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

    // Inserts a job with only the required columns and returns its job_id.
    private static object? InsertJob(Workspace workspace) => Scalar(workspace, """
        INSERT INTO meta.jobs
            (load_table, object, operation, org_alias, username, started_at, status)
        VALUES
            ('load.Contact', 'Contact', 'insert', 'hub', 'me@example.com', now(), 'running')
        RETURNING job_id
        """);

    private static object? Scalar(Workspace workspace, string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
