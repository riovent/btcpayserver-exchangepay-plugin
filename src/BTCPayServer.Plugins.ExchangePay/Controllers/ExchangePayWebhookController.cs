using System.Text;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Push;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>The address an exchange calls about new deposits of one account.</summary>
/// <remarks>
/// Anybody can call it, so the order is: how often this caller called, then the address, then the size,
/// then the content. A caller over its limit costs a count and nothing else, and a caller without the
/// address of an account is answered before a byte of its body is read.
/// </remarks>
[StopsWithRemoval]
[AllowAnonymous]
public sealed class ExchangePayWebhookController(WebhookService webhooks, WebhookRateLimit limit) : Controller
{
    /// <summary>
    /// Takes no parameters on purpose. To bind any parameter, even one that comes from the route, the
    /// framework first asks every source of values, and the one for forms reads the whole body of a caller
    /// who says it sends a form. The address is taken from the route here instead.
    /// </summary>
    /// <remarks>
    /// For the same reason the answer does not go through BTCPay Server's error pages. An answer that is
    /// only an error status is otherwise run once more as a request for the page of that error, with the
    /// caller's body still unread, and that page has a parameter to bind.
    /// </remarks>
    [HttpPost(ExchangePayConstants.WebhookRoute)]
    [IgnoreAntiforgeryToken]
    [SkipStatusCodePages]
    [RequestSizeLimit(WebhookService.MaxBodyBytes)]
    public async Task<IActionResult> Receive()
    {
        if (!limit.Admits(HttpContext.Connection.RemoteIpAddress))
            return StatusCode(StatusCodes.Status429TooManyRequests);

        var cancellationToken = HttpContext.RequestAborted;

        var accountId = RouteData.Values["accountId"] as string ?? "";
        var token = RouteData.Values["token"] as string ?? "";
        if (await webhooks.CheckAddressAsync(accountId, token, cancellationToken) is not { } call)
            return StatusCode(StatusCodes.Status404NotFound);

        // A body that says it is too large is not read at all, one that does not say is read up to the limit.
        if (Request.ContentLength > WebhookService.MaxBodyBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        string? body;
        try
        {
            body = await ReadBodyAsync(Request, cancellationToken);
        }
        catch (BadHttpRequestException ex)
        {
            // The server's own word on a body: over its limit when it came in pieces, or broken off.
            // It is the caller's fault, not a failure of this server, and is answered as such.
            return StatusCode(ex.StatusCode);
        }
        if (body is null)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in Request.Headers)
            headers[header.Key] = header.Value.ToString();

        var answer = webhooks.Handle(call, new WebhookRequest(Request.Method, headers, body));
        if (answer.Body is null)
            return StatusCode(answer.StatusCode);
        return new ContentResult { StatusCode = answer.StatusCode, Content = answer.Body, ContentType = answer.ContentType ?? "application/json" };
    }

    /// <summary>The raw body, exactly as sent: signatures are computed over it. Null when it is too large.</summary>
    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > WebhookService.MaxBodyBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
