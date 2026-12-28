using System.Net;

namespace Vinta.Tests;

public sealed class PullTests : IDisposable
{
    private static readonly Session Session =
        new("hub", "https://example.my.salesforce.com", "me@example.com", "00D!fake");

    private const string Describe = """
        {
          "name": "Contact",
          "queryable": true,
          "fields": [
            { "name": "Id", "type": "id" },
            { "name": "LastName", "type": "string" },
            { "name": "MailingAddress", "type": "address" },
            { "name": "Birthdate", "type": "date" },
            { "name": "HasOptedOutOfEmail", "type": "boolean" }
          ]
        }
        """;

    private const string FirstPage = """
        {
          "totalSize": 3,
          "done": false,
          "nextRecordsUrl": "/services/data/v66.0/query/01g000000000001-2000",
          "records": [
            { "attributes": {}, "Id": "0031", "LastName": "Lovelace",
              "Birthdate": "1815-12-10", "HasOptedOutOfEmail": false },
            { "attributes": {}, "Id": "0032", "LastName": "Hopper",
              "Birthdate": null, "HasOptedOutOfEmail": true }
          ]
        }
        """;

    private const string SecondPage = """
        {
          "totalSize": 3,
          "done": true,
          "records": [
            { "attributes": {}, "Id": "0033", "LastName": "Turing",
              "Birthdate": "1912-06-23", "HasOptedOutOfEmail": false }
          ]
        }
        """;

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vinta-tests-");
    private readonly Workspace workspace;
    private readonly List<string> queries = [];

    public PullTests()
    {
        workspace = Workspace.Open(directory.FullName);
    }

    public void Dispose()
    {
        workspace.Dispose();
        directory.Delete(recursive: true);
    }

    [Fact]
    public async Task Pull_WritesEveryPageIntoALowercaseTable()
    {
        var pulled = await Run("contact", condition: null);

        Assert.Equal(new PullResult("Contact", "raw.contact", 3), pulled);
        Assert.Equal(["Id", "LastName", "Birthdate", "HasOptedOutOfEmail"],
            workspace.Columns("raw", "contact"));
        Assert.Equal(1L, Scalar("""
            SELECT count(*) FROM raw.contact
            WHERE Id = '0033' AND LastName = 'Turing'
              AND Birthdate = DATE '1912-06-23' AND NOT HasOptedOutOfEmail
            """));
        Assert.Equal(1L, Scalar(
            "SELECT count(*) FROM raw.contact WHERE Birthdate IS NULL AND HasOptedOutOfEmail"));
    }

    [Fact]
    public async Task Pull_QueriesThePullFieldsWithTheCondition()
    {
        await Run("Contact", "LastName LIKE 'T%'");

        Assert.Equal(
            "SELECT Id, LastName, Birthdate, HasOptedOutOfEmail FROM Contact " +
                "WHERE LastName LIKE 'T%'",
            Uri.UnescapeDataString(queries[0].Split("q=")[1]));
    }

    [Fact]
    public async Task Pull_KeepsThePreviousTableWhenAPageFails()
    {
        await Run("Contact", condition: null);

        await Assert.ThrowsAsync<VintaException>(
            () => Run("Contact", condition: null, failSecondPage: true));

        Assert.Equal(3L, Scalar("SELECT count(*) FROM raw.contact"));
    }

    [Fact]
    public async Task Pull_RefusesAnObjectThatCannotBeQueried()
    {
        const string notQueryable = """{ "name": "Name", "queryable": false, "fields": [] }""";

        var error = await Assert.ThrowsAsync<VintaException>(
            () => Run("Name", condition: null, describe: notQueryable));

        Assert.Equal("Name cannot be queried.", error.Message);
        Assert.Empty(queries);
        Assert.Null(workspace.Columns("raw", "name"));
    }

    private async Task<PullResult> Run(
        string objectName,
        string? condition,
        bool failSecondPage = false,
        string describe = Describe)
    {
        using var api = new SalesforceApi(Session, Salesforce(describe, failSecondPage));

        return await Pull.RunAsync(
            api, workspace, objectName, condition, TestContext.Current.CancellationToken);
    }

    // Answers describe, then the query in two pages; the second page can fail instead.
    private DelegateHandler Salesforce(string describe, bool failSecondPage) =>
        new((request, _) =>
        {
            var path = request.RequestUri!.AbsoluteUri;
            var (status, body) = path switch
            {
                _ when path.EndsWith("/describe") => (HttpStatusCode.OK, describe),
                _ when path.Contains("query?q=") => (HttpStatusCode.OK, FirstPage),
                _ when failSecondPage => (HttpStatusCode.InternalServerError, "[]"),
                _ => (HttpStatusCode.OK, SecondPage),
            };

            if (path.Contains("query?q="))
            {
                queries.Add(path);
            }

            return Task.FromResult(
                new HttpResponseMessage(status) { Content = new StringContent(body) });
        });

    private object? Scalar(string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
