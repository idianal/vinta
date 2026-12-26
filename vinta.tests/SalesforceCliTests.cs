namespace Vinta.Tests;

// Output captured from sf 2.x, with made-up values.
public sealed class SalesforceCliTests
{
    private const string Display = """
        {
          "status": 0,
          "result": {
            "id": "00D000000000001EAA",
            "apiVersion": "68.0",
            "instanceUrl": "https://example.my.salesforce.com",
            "username": "me@example.com",
            "connectedStatus": "Connected",
            "alias": "hub"
          },
          "warnings": []
        }
        """;

    private const string Token = """
        {
          "status": 0,
          "result": { "accessToken": "00D000000000001!fake" },
          "warnings": [
            "This command exposes a sensitive Access Token that allows for subsequent activity."
          ]
        }
        """;

    private const string StaleToken = """
        {
          "status": 0,
          "result": { "accessToken": "00D000000000001!stale" },
          "warnings": [
            "This command exposes a sensitive Access Token that allows for subsequent activity.",
            "Unable to refresh auth for org hub. Your refresh token may have expired."
          ]
        }
        """;

    private const string NotFound = """
        {
          "name": "NamedOrgNotFoundError",
          "message": "Parsing --target-org \n\tNo authorization information found for hub.",
          "exitCode": 2,
          "status": 2,
          "warnings": []
        }
        """;

    private const string OtherError = """
        {
          "name": "GenericError",
          "message": "Something went\n\twrong.",
          "exitCode": 1,
          "status": 1,
          "warnings": []
        }
        """;

    [Fact]
    public void ReadSession_ReadsInstanceUsernameAndToken()
    {
        var session = SalesforceCli.ReadSession("hub", Display, Token);

        Assert.Equal(
            new Session("hub", "https://example.my.salesforce.com", "me@example.com",
                "00D000000000001!fake"),
            session);
    }

    [Fact]
    public void ReadSession_StopsWhenTheTokenCouldNotBeRefreshed()
    {
        var error = Assert.Throws<VintaException>(
            () => SalesforceCli.ReadSession("hub", Display, StaleToken));

        Assert.Contains("has expired", error.Message);
        Assert.Contains("sf org login web --alias hub", error.Message);
    }

    [Fact]
    public void ReadSession_ExplainsAnUnknownAlias()
    {
        var error = Assert.Throws<VintaException>(
            () => SalesforceCli.ReadSession("hub", NotFound, NotFound));

        Assert.Contains("no org with alias 'hub'", error.Message);
        Assert.Contains("sf org login web --alias hub", error.Message);
    }

    [Fact]
    public void ReadSession_PassesOnOtherErrorsOnOneLine()
    {
        var error = Assert.Throws<VintaException>(
            () => SalesforceCli.ReadSession("hub", Display, OtherError));

        Assert.Contains("Something went wrong.", error.Message);
        Assert.DoesNotContain("\n", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{ "status": 0, "result": {} }""")]
    public void ReadSession_RejectsUnreadableOutput(string output)
    {
        Assert.Throws<VintaException>(() => SalesforceCli.ReadSession("hub", Display, output));
    }

    [Fact]
    public void Session_KeepsTheTokenOutOfItsText()
    {
        var session = SalesforceCli.ReadSession("hub", Display, Token);

        Assert.Equal("hub (me@example.com)", session.ToString());
    }
}
