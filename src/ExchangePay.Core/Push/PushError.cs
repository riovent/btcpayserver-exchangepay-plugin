using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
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

    // Shorter than this it is no real key, and replacing it would only garble the text.
    private const int MinSecretLength = 4;
    private const string Blank = "***";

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
    /// The text without the key, the secret, the passphrase and the secrets of the connection, on one line
    /// and of a sane length. An exchange can repeat what was sent to it, as it was or as it stood in the
    /// request, so each value is also taken out the way JSON and an address write it, in any letter case.
    /// </summary>
    public static string Clean(string text, ExchangeCredentials credentials, IReadOnlyCollection<string> connectionSecrets)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in (string?[])[credentials.ApiKey, credentials.ApiSecret, credentials.Passphrase, .. connectionSecrets])
        {
            if (secret is not { Length: >= MinSecretLength })
                continue;
            forms.Add(secret);
            Add(forms, secret, Uri.EscapeDataString);
            Add(forms, secret, value => JsonEncodedText.Encode(value).ToString());
            Add(forms, secret, value => JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
        }
        // The longest first: a value that is part of a longer one must not leave the rest of the longer one standing.
        foreach (var form in forms.OrderByDescending(f => f.Length))
            text = text.Replace(form, Blank, StringComparison.OrdinalIgnoreCase);

        text = OnOneLine(text);
        if (text.Length <= MaxLength)
            return text;
        // Never half of a character that takes two.
        var cut = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return text[..cut] + "...";
    }

    private static void Add(HashSet<string> forms, string secret, Func<string, string> write)
    {
        try
        {
            forms.Add(write(secret));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // A value that cannot be written that way cannot stand that way in a text either.
        }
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
