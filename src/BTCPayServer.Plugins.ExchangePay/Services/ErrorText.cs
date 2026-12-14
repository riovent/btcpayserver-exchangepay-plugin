using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Turns an exception into text that is safe to store, log and show to the merchant.</summary>
public static class ErrorText
{
    public const int MaxLength = 300;

    public static string Describe(Exception exception, ExchangeCredentials? credentials = null)
    {
        var text = exception switch
        {
            ExchangeApiException api => api.Message,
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
            : new ExchangeApiException(api.Exchange, api.HttpStatus, api.Code, text, api.OutcomeUnknown);
    }

    /// <summary>Removes anything that looks like one of the account's secrets, then cuts the text to a sane length.</summary>
    public static string Redact(string text, ExchangeCredentials? credentials)
    {
        if (credentials is not null)
            text = credentials.Redact(text);
        text = text.ReplaceLineEndings(" ");
        return text.Length <= MaxLength ? text : text[..MaxLength] + "...";
    }
}
