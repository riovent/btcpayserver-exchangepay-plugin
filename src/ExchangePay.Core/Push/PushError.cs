using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ExchangePay.Core.Push;

/// <summary>
/// A problem on a push connection that this library words itself. Its text is the only one, besides an
/// exchange's own answer, that a push client keeps as its last problem: what any other exception says is
/// not passed on, because a framework text can name the address or the request it failed on.
/// </summary>
public sealed class PushStreamException(string message) : Exception(message);

/// <summary>Turns what went wrong on a push connection into a text that can be logged and shown as it is.</summary>
internal static class PushError
{
    /// <summary>A longer text is cut here, with three dots after it.</summary>
    internal const int MaxLength = 300;

    /// <summary>
    /// What to keep of <paramref name="exception"/>. The words of the exchange and of this library stay,
    /// without the account's key and without what <paramref name="connectionSecrets"/> names. Of anything
    /// else only its kind is told.
    /// </summary>
    public static string Describe(Exception exception, ExchangeCredentials credentials, IReadOnlyCollection<string> connectionSecrets)
    {
        var text = exception switch
        {
            ExchangeApiException or PushStreamException => exception.Message,
            OperationCanceledException or TimeoutException => "The exchange did not answer in time.",
            HttpRequestException or SocketException => "The exchange could not be reached.",
            // How a connect that found no server, or was refused by one, comes out of the socket.
            WebSocketException { InnerException: HttpRequestException or SocketException } => "The exchange could not be reached.",
            WebSocketException { WebSocketErrorCode: WebSocketError.Success } => "The connection to the exchange failed.",
            WebSocketException socket => $"The connection to the exchange failed ({socket.WebSocketErrorCode}).",
            IOException => "The connection to the exchange was lost.",
            JsonException or FormatException => "The exchange sent a message that could not be read.",
            _ => $"Unexpected error ({exception.GetType().Name})."
        };
        return Clean(text, credentials, connectionSecrets);
    }

    /// <summary>
    /// The text without the key, the secret, the passphrase and the secrets of the connection (see
    /// <see cref="ExchangeCredentials.Redact(string, IEnumerable{string?})"/>), on one line and of a sane length.
    /// </summary>
    public static string Clean(string text, ExchangeCredentials credentials, IReadOnlyCollection<string> connectionSecrets)
    {
        text = OnOneLine(credentials.Redact(text, connectionSecrets));
        if (text.Length <= MaxLength)
            return text;
        // Never half of a character that takes two.
        var cut = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return text[..cut] + "...";
    }

    private static string OnOneLine(string text)
    {
        text = text.ReplaceLineEndings(" ");
        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsControl(text[i]))
                continue;
            builder ??= new StringBuilder(text);
            builder[i] = ' ';
        }
        return builder?.ToString() ?? text;
    }
}
