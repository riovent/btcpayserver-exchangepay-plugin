using System.Net;

namespace ExchangePay.Core;

/// <summary>An error answer from an exchange API.</summary>
public sealed class ExchangeApiException : Exception
{
    public ExchangeApiException(ExchangeKind exchange, HttpStatusCode? httpStatus, string? code, string message, bool outcomeUnknown = false)
        : base($"{exchange}: {message}" + (code is null ? "" : $" (code {code})") + (httpStatus is null ? "" : $" [HTTP {(int)httpStatus}]"))
    {
        Exchange = exchange;
        HttpStatus = httpStatus;
        Code = code;
        ExchangeMessage = message;
        OutcomeUnknown = outcomeUnknown;
    }

    public ExchangeKind Exchange { get; }
    public HttpStatusCode? HttpStatus { get; }
    public string? Code { get; }
    public string ExchangeMessage { get; }

    /// <summary>
    /// True when the answer does not tell whether the request took effect: a server error, an answer that
    /// could not be read, the exchange's own "timed out, status unknown" code, or a lookup that could not
    /// tell. After a request that moves money the caller must then look the request up by its client id and
    /// must not send it again by itself. False means the exchange refused: nothing happened.
    /// </summary>
    public bool OutcomeUnknown { get; }

    public bool IsRateLimited => HttpStatus is HttpStatusCode.TooManyRequests || (int?)HttpStatus == 418;
    public bool IsAuthenticationError => HttpStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    /// <summary>
    /// True only when the exception proves that the exchange refused the request, so that nothing was moved,
    /// sold or sent. Everything else (a timeout, a dropped connection, an unreadable answer, a server error)
    /// leaves the outcome open.
    /// </summary>
    public static bool IsRefusal(Exception exception) => exception is ExchangeApiException { OutcomeUnknown: false };
}
