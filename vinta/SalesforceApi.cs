using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vinta;

/// <summary>Calls the Salesforce REST API with one session.</summary>
internal sealed class SalesforceApi : IDisposable
{
    // Pinned so every org answers the same way, whatever its newest version.
    public const string Version = "v66.0";

    private readonly Session session;
    private readonly HttpClient http;

    public SalesforceApi(Session session, HttpMessageHandler? handler = null)
    {
        this.session = session;

        http = new HttpClient(handler ?? new HttpClientHandler())
        {
            BaseAddress = new Uri($"{session.InstanceUrl}/services/data/{Version}/"),
        };

        http.DefaultRequestHeaders.Authorization = new("Bearer", session.AccessToken);
    }

    public async Task<ObjectInfo> DescribeAsync(string name, CancellationToken cancellation)
    {
        var path = $"sobjects/{Uri.EscapeDataString(name)}/describe";
        var notFound = $"{session} has no object named '{name}', or the user cannot see it.";

        return ObjectInfo.Read(await GetAsync(path, notFound, cancellation));
    }

    /// <summary>
    /// Runs a SOQL query and returns its records, reading one page at a time. Calls total with
    /// the number of records the query finds, once the first page is in.
    /// </summary>
    public async IAsyncEnumerable<JsonObject> QueryAsync(
        string soql,
        Action<int>? total,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        string? next = $"query?q={Uri.EscapeDataString(soql)}";

        while (next is not null)
        {
            var body = await GetAsync(next, notFound: null, cancellation);
            var page = JsonSerializer.Deserialize<QueryPage>(body, JsonSerializerOptions.Web)
                ?? throw new VintaException("Could not read Salesforce's query reply.");

            total?.Invoke(page.TotalSize);

            foreach (var record in page.Records)
            {
                yield return record;
            }

            // A path such as /services/data/v66.0/query/01g...-2000, or none on the last page.
            next = page.NextRecordsUrl;
        }
    }

    /// <summary>
    /// Inserts, updates or deletes up to 200 records with sObject Collections, each on its own
    /// (allOrNone=false). Returns one result per record, in the order of the records.
    /// Throws a RejectedException when Salesforce refuses the whole request, which saves
    /// nothing, and a VintaException when it does not answer, which may have saved them.
    /// </summary>
    public async Task<List<SaveResult>> SaveAsync(
        string operation,
        string objectName,
        IReadOnlyList<JsonObject> records,
        CancellationToken cancellation)
    {
        using var request = operation == "delete"
            ? new HttpRequestMessage(HttpMethod.Delete, "composite/sobjects?allOrNone=false&ids=" +
                string.Join(",", records.Select(r => Uri.EscapeDataString((string)r["Id"]!))))
            : new HttpRequestMessage(
                operation == "insert" ? HttpMethod.Post : HttpMethod.Patch, "composite/sobjects")
            {
                Content = new StringContent(
                    SaveBody(objectName, records), Encoding.UTF8, "application/json"),
            };

        var (status, body) = await SendAsync(request, cancellation);

        if (!Succeeded(status))
        {
            throw new RejectedException(Failure(status, body, notFound: null));
        }

        var results = JsonSerializer.Deserialize<List<SaveResult>>(body, JsonSerializerOptions.Web);

        // Results are matched to records by position, so anything else cannot be trusted.
        if (results is null || results.Count != records.Count)
        {
            throw new VintaException("Could not read Salesforce's reply to a save.");
        }

        return results;
    }

    public void Dispose() => http.Dispose();

    /// <summary>Turns Salesforce's error reply into one line: "CODE: message".</summary>
    internal static string ErrorText(string body)
    {
        try
        {
            // Salesforce answers with a list: [{"errorCode": "...", "message": "..."}].
            if (JsonNode.Parse(body) is JsonArray { Count: > 0 } errors)
            {
                var text = $"{(string?)errors[0]?["errorCode"]}: {(string?)errors[0]?["message"]}";
                return Regex.Replace(text, @"\s+", " ").Trim();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
        }

        return "no details given";
    }

    // {"allOrNone": false, "records": [{"attributes": {"type": "Contact"}, "LastName": ...}]}
    private static string SaveBody(string objectName, IReadOnlyList<JsonObject> records)
    {
        var array = new JsonArray();

        foreach (var record in records)
        {
            var copy = new JsonObject { ["attributes"] = new JsonObject { ["type"] = objectName } };

            foreach (var (name, value) in record)
            {
                copy[name] = value?.DeepClone();
            }

            array.Add(copy);
        }

        return new JsonObject { ["allOrNone"] = false, ["records"] = array }.ToJsonString();
    }

    private static bool Succeeded(HttpStatusCode status) => (int)status is >= 200 and < 300;

    private async Task<string> GetAsync(
        string path,
        string? notFound,
        CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var (status, body) = await SendAsync(request, cancellation);

        return Succeeded(status) ? body : throw new VintaException(Failure(status, body, notFound));
    }

    // Throws a VintaException only when Salesforce does not answer.
    private async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellation)
    {
        // Sending and reading are one step: the connection can drop during either.
        try
        {
            using var response = await http.SendAsync(request, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);

            return (response.StatusCode, body);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new VintaException($"Could not reach {session.InstanceUrl}: {e.Message}");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            // Not Ctrl-C, which cancels the caller's token, so HttpClient's timeout ran out.
            var seconds = http.Timeout.TotalSeconds;
            throw new VintaException(
                $"Salesforce did not answer within {seconds:N0} seconds. Run the command again.");
        }
    }

    private string Failure(HttpStatusCode status, string body, string? notFound) => status switch
    {
        HttpStatusCode.NotFound when notFound is not null => notFound,
        HttpStatusCode.Unauthorized =>
            $"Salesforce rejected the session for {session}. Run the command again. " +
            $"If that fails too, log in again with: sf org login web --alias {session.Alias}",
        _ => $"Salesforce answered {(int)status} {status}: {ErrorText(body)}",
    };

    private sealed record QueryPage(
        int TotalSize,
        List<JsonObject> Records,
        string? NextRecordsUrl);
}
