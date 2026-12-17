using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Turns an exception into text that is safe to store, log and show to the merchant.</summary>
public static class ErrorText
{
    public const int MaxLength = 300;

    /// <summary>
    /// What went wrong, for the merchant. An exchange's error is told as the exchange told it: its name, its
    /// own words, its code and the status of its answer. Nothing of the plugin's is put in their place.
    /// </summary>
    public static string Describe(Exception exception, ExchangeCredentials? credentials = null)
    {
        if (exception is ExchangeApiException said)
        {
            // Where the exchange's words are long, the words are what is cut: its code and the status of
            // its answer stand behind them and tell which error it was.
            var whole = said.WithMessage(Redact(said.ExchangeMessage, credentials)).Message;
            return Redact(whole, credentials, 2 * MaxLength);
        }
        var text = exception switch
        {
            AccountUnavailableException unavailable => unavailable.Message,
            AccountBusyException busy => busy.Message,
            OperationCanceledException => "The exchange did not answer in time.",
            HttpRequestException => "The exchange could not be reached.",
            NotSupportedException => "The exchange does not support this.",
            // Anything else may carry request details: say what kind of error it was and no more.
            _ => $"Unexpected error ({exception.GetType().Name})."
        };
        return Redact(text, credentials);
    }

    /// <summary>
    /// The same error without any part of the account's key in its text. An exception travels on to callers
    /// that log it and do not hold the key, so it is cleaned where the key is at hand.
    /// </summary>
    public static Exception Clean(Exception exception, ExchangeCredentials? credentials)
    {
        if (credentials is null || exception is not ExchangeApiException api)
            return exception;
        var text = credentials.Redact(api.ExchangeMessage);
        return ReferenceEquals(text, api.ExchangeMessage) || text == api.ExchangeMessage
            ? exception
            : api.WithMessage(text);
    }

    /// <summary>Removes anything that looks like one of the account's secrets, then cuts the text to a sane length.</summary>
    public static string Redact(string text, ExchangeCredentials? credentials) => Redact(text, credentials, MaxLength);

    private static string Redact(string text, ExchangeCredentials? credentials, int length)
    {
        if (credentials is not null)
            text = credentials.Redact(text);
        text = text.ReplaceLineEndings(" ");
        return text.Length <= length ? text : text[..length] + "...";
    }
}
