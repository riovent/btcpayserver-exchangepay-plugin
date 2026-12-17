using System.Net;
using System.Text;

namespace ExchangePay.Core.Exchanges;

/// <summary>
/// What an exchange said about a request it did not carry out, put together without adding to it and
/// without leaving a part of it out. An adapter passes on the exchange's own code and its own words; these
/// helpers only join the parts an answer spreads over several fields and make an answer that is a web page
/// readable. Where an exchange says nothing at all, <see cref="NoMessage"/> says so, so that nobody takes
/// this library's words for the exchange's.
/// </summary>
public static class ExchangeWords
{
    /// <summary>Stands where a message would, when an error came with a code or a status and no words.</summary>
    public const string NoMessage = "The exchange sent no message with this error.";

    /// <summary>The most that is kept of an answer that is not JSON.</summary>
    public const int MaxLength = 300;

    // A page is cut before it is read: what an error has to say stands at its top.
    private const int MaxRead = 64 * 1024;

    /// <summary>
    /// Several things an exchange said about one failure, each once and in the order given, with "; "
    /// between them. Null when none of them holds a word.
    /// </summary>
    public static string? List(IEnumerable<string?> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var kept = new List<string>();
        foreach (var part in parts)
        {
            var text = part?.Trim();
            if (string.IsNullOrEmpty(text) || kept.Exists(k => k.Contains(text, StringComparison.OrdinalIgnoreCase)))
                continue;
            kept.Add(text);
        }
        return kept.Count == 0 ? null : string.Join("; ", kept);
    }

    /// <summary>
    /// A message with what the exchange added to it in other fields, as "message (detail; detail)". A detail
    /// the message already holds is not said twice. Without a message the details stand alone. Null when
    /// nothing holds a word.
    /// </summary>
    public static string? WithDetail(string? message, params string?[] details)
    {
        ArgumentNullException.ThrowIfNull(details);
        var main = message?.Trim();
        if (string.IsNullOrEmpty(main))
            return List(details);
        var more = List(details.Where(d => d is null || !main.Contains(d.Trim(), StringComparison.OrdinalIgnoreCase)));
        return more is null ? main : $"{main} ({more})";
    }

    /// <summary>
    /// The words of an answer that is not JSON. A web page, as a gateway or a firewall in front of an
    /// exchange sends one, is read without its markup, scripts and styles; any other text is kept as it
    /// came. Always one line, never longer than <see cref="MaxLength"/>. Empty when there are no words.
    /// </summary>
    public static string Readable(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "";
        var text = body.Length > MaxRead ? body[..MaxRead] : body;
        if (LooksLikeMarkup(text))
            text = WebUtility.HtmlDecode(WithoutMarkup(text));
        text = OneLine(text);
        return text.Length > MaxLength ? text[..MaxLength] : text;
    }

    private static bool LooksLikeMarkup(string text)
    {
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || c == (char)0xFEFF)
                continue;
            return c == '<';
        }
        return false;
    }

    // One pass, so that no page, however it is built, can make this slow.
    private static string WithoutMarkup(string text)
    {
        var words = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '<')
            {
                words.Append(text[i++]);
                continue;
            }
            var end = StartsAt(text, i, "<!--") ? After(text, i, "-->")
                : StartsAt(text, i, "<script") ? After(text, i, "</script")
                : StartsAt(text, i, "<style") ? After(text, i, "</style")
                : i;
            var close = end < 0 ? -1 : text.IndexOf('>', end);
            // Something opened and never closed: nothing after it is words.
            if (close < 0)
                break;
            words.Append(' ');
            i = close + 1;
        }
        return words.ToString();
    }

    private static bool StartsAt(string text, int index, string what) =>
        string.Compare(text, index, what, 0, what.Length, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>Where <paramref name="closing"/> begins after <paramref name="index"/>, or -1.</summary>
    private static int After(string text, int index, string closing) =>
        text.IndexOf(closing, index, StringComparison.OrdinalIgnoreCase);

    private static string OneLine(string text)
    {
        var line = new StringBuilder(text.Length);
        var gap = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == (char)0xFEFF)
            {
                gap = line.Length > 0;
                continue;
            }
            if (gap)
                line.Append(' ');
            gap = false;
            line.Append(c);
        }
        return line.ToString();
    }
}
