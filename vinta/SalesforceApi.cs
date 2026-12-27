using System.Net;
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

    private async Task<string> GetAsync(
        string path,
        string notFound,
        CancellationToken cancellation)
    {
        HttpResponseMessage response;

        try
        {
            response = await http.GetAsync(path, cancellation);
        }
        catch (HttpRequestException e)
        {
            throw new VintaException($"Could not reach {session.InstanceUrl}: {e.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellation);

            if (response.IsSuccessStatusCode)
            {
                return body;
            }

            throw response.StatusCode switch
            {
                HttpStatusCode.NotFound => new VintaException(notFound),
                HttpStatusCode.Unauthorized => new VintaException(
                    $"Salesforce rejected the session for {session}. Run the command again. " +
                    $"If that fails too, log in again with: sf org login web --alias " +
                    session.Alias),
                var status => new VintaException(
                    $"Salesforce answered {(int)status} {status}: {ErrorText(body)}"),
            };
        }
    }
}
