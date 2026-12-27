using System.Diagnostics;
using System.Net;

namespace Vinta.Tests;

public sealed class SalesforceApiTests
{
    private static readonly Session Session =
        new("hub", "https://example.my.salesforce.com", "me@example.com", "00D!fake");

    [Fact]
    public async Task Describe_SendsTheTokenToTheVersionedPath()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, ObjectInfoTests.Account);
        using var api = new SalesforceApi(Session, handler);

        var info = await api.DescribeAsync("Account", TestContext.Current.CancellationToken);

        Assert.Equal("Account", info.Name);
        Assert.Equal(
            "https://example.my.salesforce.com/services/data/v66.0/sobjects/Account/describe",
            Assert.Single(handler.Uris));
        Assert.Equal("Bearer 00D!fake", handler.Authorization);
    }

    [Fact]
    public async Task Describe_ExplainsAnUnknownObject()
    {
        var handler = new FakeHandler(HttpStatusCode.NotFound, """
            [{ "errorCode": "NOT_FOUND", "message": "The requested resource does not exist" }]
            """);
        using var api = new SalesforceApi(Session, handler);

        var error = await Assert.ThrowsAsync<VintaException>(
            () => api.DescribeAsync("Acount", TestContext.Current.CancellationToken));

        Assert.Contains("no object named 'Acount'", error.Message);
    }

    [Fact]
    public async Task Describe_ExplainsARejectedSession()
    {
        var handler = new FakeHandler(HttpStatusCode.Unauthorized,
            """[{ "errorCode": "INVALID_SESSION_ID", "message": "Session expired or invalid" }]""");
        using var api = new SalesforceApi(Session, handler);

        var error = await Assert.ThrowsAsync<VintaException>(
            () => api.DescribeAsync("Account", TestContext.Current.CancellationToken));

        Assert.Contains("rejected the session", error.Message);
        Assert.Contains("sf org login web --alias hub", error.Message);
        Assert.DoesNotContain("00D!fake", error.Message);
    }

    [Fact]
    public async Task Describe_PassesOnOtherErrors()
    {
        var handler = new FakeHandler(HttpStatusCode.Forbidden, """
            [{ "errorCode": "REQUEST_LIMIT_EXCEEDED", "message": "TotalRequests Limit exceeded." }]
            """);
        using var api = new SalesforceApi(Session, handler);

        var error = await Assert.ThrowsAsync<VintaException>(
            () => api.DescribeAsync("Account", TestContext.Current.CancellationToken));

        Assert.Equal(
            "Salesforce answered 403 Forbidden: " +
            "REQUEST_LIMIT_EXCEEDED: TotalRequests Limit exceeded.",
            error.Message);
    }

    [Fact]
    public async Task Query_ReadsEveryPage()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """
            {
              "totalSize": 3,
              "done": false,
              "nextRecordsUrl": "/services/data/v66.0/query/01g000000000001-2000",
              "records": [
                { "attributes": { "type": "Account" }, "Id": "001000000000001AAA" },
                { "attributes": { "type": "Account" }, "Id": "001000000000002AAA" }
              ]
            }
            """, """
            {
              "totalSize": 3,
              "done": true,
              "records": [
                { "attributes": { "type": "Account" }, "Id": "001000000000003AAA" }
              ]
            }
            """);
        using var api = new SalesforceApi(Session, handler);

        var ids = new List<string?>();

        var total = 0;

        await foreach (var record in api.QueryAsync(
            "SELECT Id FROM Account", size => total = size, TestContext.Current.CancellationToken))
        {
            ids.Add((string?)record["Id"]);
        }

        Assert.Equal(["001000000000001AAA", "001000000000002AAA", "001000000000003AAA"], ids);
        Assert.Equal(3, total);
        Assert.Equal(
            [
                "https://example.my.salesforce.com/services/data/v66.0/query" +
                    "?q=SELECT%20Id%20FROM%20Account",
                "https://example.my.salesforce.com/services/data/v66.0/query" +
                    "/01g000000000001-2000",
            ],
            handler.Uris);
    }

    [Fact]
    public async Task Query_ReadsAnEmptyResult()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """
            { "totalSize": 0, "done": true, "records": [] }
            """);
        using var api = new SalesforceApi(Session, handler);

        var cancellation = TestContext.Current.CancellationToken;
        var records = api.QueryAsync("SELECT Id FROM Account", total: null, cancellation);

        Assert.Empty(await records.ToListAsync(cancellation));
    }

    [Fact]
    public async Task Describe_ExplainsAFailedConnection()
    {
        var error = await DescribeFailure(
            (_, _) => throw new HttpRequestException("Connection refused"));

        Assert.Equal(
            "Could not reach https://example.my.salesforce.com: Connection refused",
            error.Message);
    }

    [Fact]
    public async Task Describe_ExplainsAConnectionDroppedWhileReading()
    {
        var error = await DescribeFailure((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new DroppingContent() }));

        Assert.StartsWith("Could not reach https://example.my.salesforce.com", error.Message);
    }

    [Fact]
    public async Task Describe_ExplainsATimeout()
    {
        // HttpClient reports its own timeout as a cancellation the caller did not ask for.
        var error = await DescribeFailure((_, _) => throw new TaskCanceledException());

        Assert.Equal(
            "Salesforce did not answer within 100 seconds. Run the command again.",
            error.Message);
    }

    [Fact]
    public async Task Describe_LeavesCtrlCToTheCaller()
    {
        using var stop = new CancellationTokenSource();
        var handler = new DelegateHandler(async (_, cancellation) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new UnreachableException();
        });
        using var api = new SalesforceApi(Session, handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => api.DescribeAsync("Account", stop.Token));
    }

    [Theory]
    [InlineData("""[{ "errorCode": "X", "message": "One\n\ttwo" }]""", "X: One two")]
    [InlineData("<html>Bad gateway</html>", "no details given")]
    [InlineData("", "no details given")]
    [InlineData("[]", "no details given")]
    public void ErrorText_MakesOneLine(string body, string expected)
    {
        Assert.Equal(expected, SalesforceApi.ErrorText(body));
    }

    private static async Task<VintaException> DescribeFailure(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        using var api = new SalesforceApi(Session, new DelegateHandler(send));

        return await Assert.ThrowsAsync<VintaException>(
            () => api.DescribeAsync("Account", TestContext.Current.CancellationToken));
    }

    // Answers each request by running the given code.
    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    // A reply whose connection drops before the body is read.
    private sealed class DroppingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context) =>
            throw new IOException("Connection reset by peer");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    // Answers requests with the given replies in turn and remembers what was sent.
    private sealed class FakeHandler(HttpStatusCode status, params string[] bodies)
        : HttpMessageHandler
    {
        public List<string> Uris { get; } = [];

        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!.AbsoluteUri);
            Authorization = request.Headers.Authorization?.ToString();

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(bodies[Uris.Count - 1]),
            });
        }
    }
}
