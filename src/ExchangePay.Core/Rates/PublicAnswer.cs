using System.Net;
using System.Text.Json;

namespace ExchangePay.Core.Rates;

/// <summary>
/// How every source of prices asks: one public address, no key, and the answer read as JSON. The sources
/// differ in the address and in what they read out of the answer, and in nothing else.
/// </summary>
internal static class PublicAnswer
{
    /// <summary>Asks the address and hands the answer to <paramref name="read"/>.</summary>
    public static Task<T> ReadAsync<T>(HttpClient http, string url, Func<JsonElement, T> read, CancellationToken cancellationToken) =>
        ReadAsync(http, url, (root, _) => read(root), cancellationToken);

    /// <summary>Asks the address and hands the answer, with the status it came with, to <paramref name="read"/>.</summary>
    public static async Task<T> ReadAsync<T>(HttpClient http, string url, Func<JsonElement, HttpStatusCode, T> read, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await ReadAsync(http, request, read, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the request and hands the answer to <paramref name="read"/> while it is open: what
    /// <paramref name="read"/> returns must not hold on to the answer. An error status is an
    /// <see cref="HttpRequestException"/>, and an answer that is no JSON a <see cref="JsonException"/>.
    /// The answer is taken in whole before it is read, so the limit the caller's <see cref="HttpClient"/>
    /// sets on the size of an answer holds here.
    /// </summary>
    public static async Task<T> ReadAsync<T>(HttpClient http, HttpRequestMessage request, Func<JsonElement, HttpStatusCode, T> read, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return read(doc.RootElement, response.StatusCode);
    }
}
