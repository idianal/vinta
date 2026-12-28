using System.Net;

namespace Vinta.Tests;

// Answers each request by running the given code.
internal sealed class DelegateHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) => send(request, cancellationToken);
}

// A reply whose connection drops before the body is read.
internal sealed class DroppingContent : HttpContent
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
internal sealed class FakeHandler(HttpStatusCode status, params string[] bodies)
    : HttpMessageHandler
{
    public List<string> Uris { get; } = [];

    public List<string> Methods { get; } = [];

    public List<string?> Bodies { get; } = [];

    public string? Authorization { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Uris.Add(request.RequestUri!.AbsoluteUri);
        Methods.Add(request.Method.Method);
        Bodies.Add(request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken));
        Authorization = request.Headers.Authorization?.ToString();

        return new HttpResponseMessage(status)
        {
            Content = new StringContent(bodies[Uris.Count - 1]),
        };
    }
}
