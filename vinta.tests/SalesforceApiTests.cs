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
            handler.Uri);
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

    [Theory]
    [InlineData("""[{ "errorCode": "X", "message": "One\n\ttwo" }]""", "X: One two")]
    [InlineData("<html>Bad gateway</html>", "no details given")]
    [InlineData("", "no details given")]
    [InlineData("[]", "no details given")]
    public void ErrorText_MakesOneLine(string body, string expected)
    {
        Assert.Equal(expected, SalesforceApi.ErrorText(body));
    }

    // Answers every request with the same reply and remembers what was sent.
    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Uri { get; private set; }

        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri = request.RequestUri?.ToString();
            Authorization = request.Headers.Authorization?.ToString();

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body),
            });
        }
    }
}
