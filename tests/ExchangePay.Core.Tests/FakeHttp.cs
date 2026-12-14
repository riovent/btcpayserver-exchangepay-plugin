using System.Net;
using System.Text;

namespace ExchangePay.Core.Tests;

/// <summary>
/// Answers requests from a queue of canned responses and records what was sent. No network access.
/// </summary>
public sealed class FakeHttp : HttpMessageHandler
{
    private readonly List<Func<HttpRequestMessage, HttpResponseMessage?>> _routes = new();

    public List<RecordedRequest> Requests { get; } = new();

    /// <summary>Answers any request whose path (and query, when given) contains <paramref name="pathContains"/>.</summary>
    public FakeHttp On(string pathContains, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes.Add(r => r.RequestUri!.PathAndQuery.Contains(pathContains, StringComparison.Ordinal)
            ? new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
            : null);
        return this;
    }

    /// <summary>Answers with a function of the request, for paging tests.</summary>
    public FakeHttp On(Func<HttpRequestMessage, string?> responder)
    {
        _routes.Add(r => responder(r) is { } json
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
            : null);
        return this;
    }

    public HttpClient Client() => new(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            body));
        foreach (var route in _routes)
        {
            if (route(request) is { } response)
                return response;
        }
        throw new InvalidOperationException($"No fake response for {request.Method} {request.RequestUri}");
    }
}

public sealed record RecordedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string Query(string name) =>
        System.Web.HttpUtility.ParseQueryString(Uri.Query)[name] ?? throw new KeyNotFoundException(name);
}

public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>Moves the monotonic clock ahead of the real one, so a test can let time pass on it without waiting.</summary>
    public TimeSpan MonotonicAhead { get; set; }

    public override long GetTimestamp() => base.GetTimestamp() + (long)(MonotonicAhead.TotalSeconds * TimestampFrequency);
}
