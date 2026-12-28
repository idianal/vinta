using System.Net;
using System.Text.Json.Nodes;

namespace Vinta.Tests;

public sealed class PushTests : IDisposable
{
    private static readonly Session Session =
        new("hub", "https://example.my.salesforce.com", "me@example.com", "00D!fake");

    private static readonly ObjectInfo Contact = new(
        "Contact",
        Queryable: true,
        Fields:
        [
            new("Id", "id"),
            new("LastName", "string", Createable: true, Updateable: true, Nillable: false),
            new("FirstName", "string", Createable: true, Updateable: true),
        ],
        Createable: true,
        Updateable: true,
        Deletable: true);

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vinta-tests-");
    private readonly Workspace workspace;
    private readonly List<int> requestSizes = [];
    private int created;

    public PushTests()
    {
        workspace = Workspace.Open(directory.FullName);

        // 450 contacts; number 7 has no last name, which Salesforce refuses.
        workspace.Execute("""
            CREATE TABLE load.contact_insert AS
            SELECT range AS _source_id,
                   CASE WHEN range <> 7 THEN 'Contact ' || range END AS lastName
            FROM range(450)
            """);
    }

    public void Dispose()
    {
        workspace.Dispose();
        directory.Delete(recursive: true);
    }

    [Fact]
    public void Plan_CountsWhatAFirstPushWouldSend()
    {
        var plan = Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "insert");

        Assert.Equal(new PushPlan(ToSend: 450, Sending: 0, Succeeded: 0), plan);
    }

    [Fact]
    public async Task Plan_CountsWhatARerunWouldSend()
    {
        await Run("insert", Salesforce());

        var plan = Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "insert");

        Assert.Equal(new PushPlan(ToSend: 1, Sending: 0, Succeeded: 449), plan);
    }

    [Fact]
    public void Plan_RefusesInvalidColumns()
    {
        workspace.Execute("ALTER TABLE load.contact_insert ADD COLUMN CreatedDate TIMESTAMPTZ");

        var error = Assert.Throws<VintaException>(
            () => Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "insert"));

        Assert.Equal(
            "load.contact_insert cannot be pushed to Contact:\n" +
                "  - CreatedDate is not a field of Contact",
            error.Message);
    }

    [Fact]
    public async Task Plan_RefusesAnInsertWithRowsStillSending()
    {
        await Run("insert", Salesforce());
        workspace.Execute(
            "UPDATE load.contact_insert SET _vinta_status = 'sending' WHERE _source_id < 3");

        var error = Assert.Throws<VintaException>(
            () => Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "insert"));

        Assert.StartsWith("3 rows of load.contact_insert are still sending", error.Message);
    }

    [Fact]
    public async Task Plan_RefusesATableHoldingResultsOfAnotherOperation()
    {
        await Run("insert", Salesforce());
        workspace.Execute("ALTER TABLE load.contact_insert ADD COLUMN Id VARCHAR");

        var error = Assert.Throws<VintaException>(
            () => Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "delete"));

        Assert.Equal(
            $"load.contact_insert was pushed with insert before (job {LastJob().Id}). " +
                "A table serves one operation: delete from a separate table, " +
                "such as load.contact_delete.",
            error.Message);
    }

    [Fact]
    public async Task Run_RecordsTheJob()
    {
        await Run("insert", Salesforce());

        Assert.Equal(1L, workspace.Scalar($"""
            SELECT count(*) FROM meta.jobs
            WHERE job_id = {LastJob().Id} AND finished_at >= started_at
              AND load_table = 'load.contact_insert' AND object = 'Contact'
              AND operation = 'insert' AND org_alias = 'hub' AND username = 'me@example.com'
            """));
    }

    [Fact]
    public async Task Run_AddsTheResultColumnsFirst()
    {
        Assert.False(LoadTable.Find(workspace, "load.contact_insert").HasResults);

        await Run("insert", Salesforce());

        Assert.True(LoadTable.Find(workspace, "load.contact_insert").HasResults);
    }

    [Fact]
    public async Task Insert_SendsEveryRowInRequestsOf200AndWritesEachResult()
    {
        var (succeeded, failed) = await Run("insert", Salesforce());

        Assert.Equal((449L, 1L), (succeeded, failed));
        Assert.Equal([200, 200, 50], requestSizes);
        Assert.Equal(449L, Count(
            "_vinta_status = 'succeeded' " +
            "AND _vinta_id LIKE '003%' AND _vinta_error IS NULL"));
        Assert.Equal(
            "REQUIRED_FIELD_MISSING: Required fields: [LastName]",
            workspace.Scalar("SELECT _vinta_error FROM load.contact_insert WHERE _source_id = 7"));
    }

    [Fact]
    public async Task Insert_RecordsTheJobOnEverySentRow()
    {
        await Run("insert", Salesforce());

        var job = LastJob();
        Assert.Equal(450L, Count($"_vinta_job_id = {job.Id}"));
        Assert.Equal(
            ("finished", 450L, 449L, 1L), (job.Status, job.Sent, job.Succeeded, job.Failed));
    }

    [Fact]
    public async Task Insert_SendsOnlyTheFailedRowsAgain()
    {
        await Run("insert", Salesforce());
        workspace.Execute("UPDATE load.contact_insert SET lastName = 'Fixed' WHERE _source_id = 7");
        requestSizes.Clear();

        var (succeeded, failed) = await Run("insert", Salesforce());

        Assert.Equal((1L, 0L), (succeeded, failed));
        Assert.Equal([1], requestSizes);
        Assert.Equal(
            "succeeded",
            workspace.Scalar("SELECT _vinta_status FROM load.contact_insert WHERE _source_id = 7"));
    }

    [Fact]
    public async Task Insert_SendsFieldsAsDescribeSpellsThem()
    {
        string? body = null;

        await Run("insert", Salesforce(onBody: b => body ??= b));

        Assert.Contains("\"LastName\":\"Contact 0\"", body);
        Assert.DoesNotContain("_source_id", body);
    }

    [Fact]
    public async Task Refused_MarksTheRequestsRowsFailedAndStops()
    {
        var refusing = new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    """[{ "errorCode": "REQUEST_LIMIT_EXCEEDED", "message": "Limit." }]"""),
            }));

        var error = await Assert.ThrowsAsync<VintaException>(() => Run("insert", refusing));

        Assert.Contains("REQUEST_LIMIT_EXCEEDED", error.Message);
        var job = LastJob();
        Assert.Equal(
            ("error", 200L, 0L, 200L), (job.Status, job.Sent, job.Succeeded, job.Failed));
        Assert.Equal(200L, Count(
            "_vinta_status = 'failed' AND _vinta_error LIKE '%REQUEST_LIMIT_EXCEEDED%'"));
        Assert.Equal(250L, Count("_vinta_status IS NULL"));
    }

    [Fact]
    public async Task NoAnswer_LeavesTheRequestsRowsSendingAndStops()
    {
        var requests = 0;
        var salesforce = Answer();
        var dropping = new DelegateHandler((request, cancellation) => ++requests == 2
            ? throw new HttpRequestException("Connection reset")
            : salesforce(request, cancellation));

        var error = await Assert.ThrowsAsync<VintaException>(() => Run("insert", dropping));

        Assert.Contains("stay sending", error.Message);
        Assert.Contains("Check the target", error.Message);
        Assert.Equal(200L, Count("_vinta_status IN ('succeeded', 'failed')"));
        Assert.Equal(200L, Count("_vinta_status = 'sending'"));
        Assert.Equal(50L, Count("_vinta_status IS NULL"));
    }

    [Fact]
    public async Task CtrlC_LetsTheCurrentRequestFinishThenStops()
    {
        using var stop = new CancellationTokenSource();
        var salesforce = Answer();
        var stopping = new DelegateHandler(async (request, cancellation) =>
        {
            await stop.CancelAsync();
            return await salesforce(request, cancellation);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunUntil("insert", stopping, stop.Token));

        Assert.Equal([200], requestSizes);
        Assert.Equal(200L, Count("_vinta_status IN ('succeeded', 'failed')"));
        Assert.Equal(0L, Count("_vinta_status = 'sending'"));
        Assert.Equal(("stopped", 200L), (LastJob().Status, LastJob().Sent));
    }

    [Fact]
    public async Task EarlierPush_NamesTheJobOfAnotherOperation()
    {
        await Run("insert", Salesforce());
        var load = LoadTable.Find(workspace, "load.contact_insert");

        Assert.Null(load.EarlierPush("insert"));
        Assert.Equal(new EarlierPush(LastJob().Id, "insert"), load.EarlierPush("delete"));
    }

    [Fact]
    public void EarlierPush_IgnoresATableNeverPushed()
    {
        var load = LoadTable.Find(workspace, "load.contact_insert");

        Assert.Null(load.EarlierPush("delete"));
    }

    [Fact]
    public async Task EarlierPush_FindsResultsWithNoJobInThisWorkspace()
    {
        await Run("insert", Salesforce());
        workspace.Execute("UPDATE load.contact_insert SET _vinta_job_id = 99 WHERE _source_id = 5");
        var load = LoadTable.Find(workspace, "load.contact_insert");

        Assert.Equal(new EarlierPush(null, null), load.EarlierPush("insert"));
    }

    [Fact]
    public async Task EarlierPush_FindsResultsWithoutJobIds()
    {
        await Run("insert", Salesforce());
        workspace.Execute("ALTER TABLE load.contact_insert DROP COLUMN _vinta_job_id");
        var load = LoadTable.Find(workspace, "load.contact_insert");

        Assert.Equal(new EarlierPush(null, null), load.EarlierPush("insert"));
    }

    [Fact]
    public async Task EarlierPush_IgnoresJobIdsWithoutResults()
    {
        await Run("insert", Salesforce());
        workspace.Execute("""
            CREATE TABLE load.copy_contact_update AS
            SELECT _source_id AS Id, LastName, _vinta_job_id FROM load.contact_insert
            """);
        var load = LoadTable.Find(workspace, "load.copy_contact_update");

        Assert.Null(load.EarlierPush("update"));
    }

    [Fact]
    public async Task Plan_RefusesResultsWithNoJobInThisWorkspace()
    {
        await Run("insert", Salesforce());
        workspace.Execute("DELETE FROM meta.jobs");

        var error = Assert.Throws<VintaException>(
            () => Push.Plan(LoadTable.Find(workspace, "load.contact_insert"), Contact, "insert"));

        Assert.Equal(
            "load.contact_insert holds results of a push this workspace has no job for, so " +
                "vinta cannot tell what they mean. Drop its _vinta_ columns to push its rows " +
                "as new.",
            error.Message);
    }

    [Fact]
    public async Task Run_ReportsTheErrorThatStoppedThePushEvenIfTheJobCannotBeWritten()
    {
        using var stop = new CancellationTokenSource();
        var salesforce = Answer();
        var stopping = new DelegateHandler(async (request, cancellation) =>
        {
            // The job's end cannot be written without its table.
            workspace.Execute("DROP TABLE meta.jobs");
            await stop.CancelAsync();
            return await salesforce(request, cancellation);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunUntil("insert", stopping, stop.Token));
    }

    [Fact]
    public async Task Delete_SendsOnlyTheIds()
    {
        workspace.Execute("""
            CREATE TABLE load.contact_delete AS
            SELECT '003' || range AS Id, 'Kept' AS LastName FROM range(3)
            """);
        string? uri = null;
        var salesforce = Answer();
        var deleting = new DelegateHandler((request, cancellation) =>
        {
            uri = request.RequestUri!.Query;
            return salesforce(request, cancellation);
        });

        var load = LoadTable.Find(workspace, "load.contact_delete");
        using var api = new SalesforceApi(Session, deleting);
        var stop = TestContext.Current.CancellationToken;
        var (_, counts) = await Push.RunAsync(
            api, workspace, load, Contact, "delete", Session, toSend: 3, stop);

        Assert.Equal((3L, 3L, 0L), (counts.Sent, counts.Succeeded, counts.Failed));
        Assert.Equal("?allOrNone=false&ids=0030,0031,0032", uri);
    }

    // Runs a push of load.contact_insert, as the command does, and gives its counts.
    private Task<(long Succeeded, long Failed)> Run(string operation, HttpMessageHandler handler) =>
        RunUntil(operation, handler, TestContext.Current.CancellationToken);

    // Runs a push that the given token can stop, as Ctrl-C does.
    private async Task<(long Succeeded, long Failed)> RunUntil(
        string operation,
        HttpMessageHandler handler,
        CancellationToken stop)
    {
        var load = LoadTable.Find(workspace, "load.contact_insert");
        using var api = new SalesforceApi(Session, handler);
        var toSend = load.CountToSend(operation);
        var (_, counts) = await Push.RunAsync(
            api, workspace, load, Contact, operation, Session, toSend, stop);

        return (counts.Succeeded, counts.Failed);
    }

    // The latest job, as meta.jobs records it.
    private (long Id, string Status, long Sent, long Succeeded, long Failed) LastJob()
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = """
            SELECT job_id, status, rows_sent, rows_succeeded, rows_failed
            FROM meta.jobs ORDER BY job_id DESC LIMIT 1
            """;
        using var reader = command.ExecuteReader();
        reader.Read();

        return (reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4));
    }

    private DelegateHandler Salesforce(Action<string>? onBody = null) => new(Answer(onBody));

    // Answers like sObject Collections: a new Id per record, or an error without a LastName.
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer(
        Action<string>? onBody = null) => async (request, cancellation) =>
    {
        JsonNode?[] records;

        if (request.Content is null)
        {
            var ids = request.RequestUri!.Query.Split("ids=")[1].Split(',');
            records = ids.Select(id => (JsonNode?)new JsonObject { ["LastName"] = id }).ToArray();
        }
        else
        {
            var body = await request.Content.ReadAsStringAsync(cancellation);
            onBody?.Invoke(body);
            records = JsonNode.Parse(body)!["records"]!.AsArray().ToArray();
        }

        requestSizes.Add(records.Length);

        var results = new JsonArray();

        foreach (var record in records)
        {
            results.Add(record!["LastName"] is null
                ? JsonNode.Parse("""
                    { "id": null, "success": false, "errors": [{
                        "statusCode": "REQUIRED_FIELD_MISSING",
                        "message": "Required fields: [LastName]" }] }
                    """)
                : new JsonObject
                {
                    ["id"] = $"003{++created:D15}",
                    ["success"] = true,
                    ["errors"] = new JsonArray(),
                });
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(results.ToJsonString()),
        };
    };

    private long Count(string condition) =>
        workspace.CountRows("load", "contact_insert", condition);
}
