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
        Execute("""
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
            Scalar("SELECT _vinta_error FROM load.contact_insert WHERE _source_id = 7"));
    }

    [Fact]
    public async Task Insert_SendsOnlyTheFailedRowsAgain()
    {
        await Run("insert", Salesforce());
        Execute("UPDATE load.contact_insert SET lastName = 'Fixed' WHERE _source_id = 7");
        requestSizes.Clear();

        var (succeeded, failed) = await Run("insert", Salesforce());

        Assert.Equal((1L, 0L), (succeeded, failed));
        Assert.Equal([1], requestSizes);
        Assert.Equal(
            "succeeded",
            Scalar("SELECT _vinta_status FROM load.contact_insert WHERE _source_id = 7"));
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
            () => Run("insert", stopping, stop.Token));

        Assert.Equal([200], requestSizes);
        Assert.Equal(200L, Count("_vinta_status IN ('succeeded', 'failed')"));
        Assert.Equal(0L, Count("_vinta_status = 'sending'"));
    }

    [Fact]
    public async Task Delete_SendsOnlyTheIds()
    {
        Execute("""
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
        load.AddResultColumns();
        using var api = new SalesforceApi(Session, deleting);
        var result = await Push.RunAsync(api, load, Contact, "delete", default);

        Assert.Equal((3L, 0L), result);
        Assert.Equal("?allOrNone=false&ids=0030,0031,0032", uri);
    }

    private async Task<(long, long)> Run(
        string operation,
        HttpMessageHandler handler,
        CancellationToken stop = default)
    {
        var load = LoadTable.Find(workspace, "load.contact_insert");
        load.AddResultColumns();
        using var api = new SalesforceApi(Session, handler);

        return await Push.RunAsync(api, load, Contact, operation, stop);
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

    private object? Count(string condition) =>
        Scalar($"SELECT count(*) FROM load.contact_insert WHERE {condition}");

    private object? Scalar(string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Execute(string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
