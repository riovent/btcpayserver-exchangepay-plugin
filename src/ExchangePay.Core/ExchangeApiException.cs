using System.Net;

namespace ExchangePay.Core;

/// <summary>An error answer from an exchange API.</summary>
public sealed class ExchangeApiException : Exception
{
    public ExchangeApiException(ExchangeKind exchange, HttpStatusCode? httpStatus, string? code, string message, bool outcomeUnknown = false)
        : this(exchange, httpStatus, code, message, outcomeUnknown, httpStatus)
    {
    }

    /// <summary>
    /// For an answer whose HTTP status says less than its body. Several exchanges answer 200 and put the
    /// error in the body; the adapter then reads <paramref name="httpStatus"/> from the error code, so that
    /// callers can tell a refused key from a rate limit. <paramref name="answeredWith"/> is the status the
    /// exchange really sent, and the only one the text shows: a person reading the error is told what the
    /// exchange said, not what this library made of it.
    /// </summary>
    public ExchangeApiException(ExchangeKind exchange, HttpStatusCode? httpStatus, string? code, string message, bool outcomeUnknown, HttpStatusCode? answeredWith)
        : base(Text(exchange, message, code, answeredWith))
    {
        Exchange = exchange;
        HttpStatus = httpStatus;
        Code = code;
        ExchangeMessage = message;
        OutcomeUnknown = outcomeUnknown;
        AnsweredWith = answeredWith;
    }

    public ExchangeKind Exchange { get; }

    /// <summary>
    /// What kind of error it is, as an HTTP status: the answer's own status, or the adapter's reading of
    /// the error code where the exchange answers 200 whatever happened. See <see cref="AnsweredWith"/>.
    /// </summary>
    public HttpStatusCode? HttpStatus { get; }

    /// <summary>The HTTP status the exchange answered with. Null when the error did not come as an HTTP answer.</summary>
    public HttpStatusCode? AnsweredWith { get; }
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

    /// <summary>The same error with other words, for a text cleaned of secrets or one that says what was being done.</summary>
    public ExchangeApiException WithMessage(string message, bool? outcomeUnknown = null) =>
        new(Exchange, HttpStatus, Code, message, outcomeUnknown ?? OutcomeUnknown, AnsweredWith);

    // The exchange, its words, its code, and the status of its answer when that says something: a success
    // status beside an error would only confuse.
    private static string Text(ExchangeKind exchange, string message, string? code, HttpStatusCode? answeredWith) =>
        $"{NameOf(exchange)}: {message}"
        + (code is null ? "" : $" (code {code})")
        + (answeredWith is { } status && (int)status is < 200 or >= 300 ? $" [HTTP {(int)status}]" : "");

    /// <summary>The exchange as people know it ("OKX", "WhiteBIT"), for the text a person reads.</summary>
    private static string NameOf(ExchangeKind exchange) =>
        Exchanges.ExchangeRegistry.All.FirstOrDefault(d => d.Kind == exchange)?.DisplayName ?? exchange.ToString();
}
