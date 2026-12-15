using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// What a browser would ask for next from a page with a list: the address behind a link, the address a
/// form that is sent with GET makes of its fields, and the address a page loads itself again from. A test
/// opens the next page from one of these, so what the page printed is what decides where it leads.
/// </summary>
internal static partial class ListAddresses
{
    /// <summary>An address a page printed, taken apart.</summary>
    /// <param name="Path">The path, without what follows "?" and "#".</param>
    /// <param name="Query">What follows "?": each name once.</param>
    /// <param name="Fragment">The part of the page it leads to, without "#"; empty when it names none.</param>
    public sealed record Address(string Path, IReadOnlyDictionary<string, string> Query, string Fragment)
    {
        public string? Text(string name) => Query.GetValueOrDefault(name);

        /// <summary>A number of the address; 0 when it is not there, as a page takes it.</summary>
        public int Number(string name) => int.TryParse(Text(name), out var number) ? number : 0;
    }

    public static Address Of(string? address)
    {
        Assert.False(string.IsNullOrEmpty(address), "The page printed no address here.");
        var uri = new Uri(new Uri(Pages.Root), address);
        var query = QueryHelpers.ParseQuery(uri.Query);
        // A name that is there twice would be read as its first value by one page and as both by another.
        Assert.All(query, pair => Assert.Single(pair.Value));
        return new Address(uri.AbsolutePath, query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.Ordinal),
            uri.Fragment.TrimStart('#'));
    }

    /// <summary>
    /// The address a browser goes to when the form is sent as it was rendered: its action, with the fields
    /// in place of whatever followed "?" there. A field the test changes is one a person changed first.
    /// </summary>
    public static Address Sent(RenderedView form, params (string Name, string Value)[] changed)
    {
        Assert.Equal("get", form.Attribute("method"), ignoreCase: true);
        var action = Of(form.Attribute("action"));
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var select in form.Parts("select[name]"))
        {
            var options = select.Parts("option");
            var chosen = options.FirstOrDefault(option => option.Attribute("selected") is not null) ?? options[0];
            fields[select.Attribute("name")!] = chosen.Attribute("value") ?? chosen.Text;
        }
        foreach (var input in form.Parts("input[name]"))
            fields[input.Attribute("name")!] = input.Attribute("value") ?? "";
        foreach (var (name, value) in changed)
        {
            Assert.True(fields.ContainsKey(name), $"The form has no field \"{name}\".");
            fields[name] = value;
        }
        return action with { Query = fields };
    }

    /// <summary>The address the page loads itself again from, and after how many seconds; null when it does not.</summary>
    public static (int Seconds, Address Address)? Refresh(RenderedView view)
    {
        if (view.Section("PageHeadContent") is not { } head || MetaRefresh().Match(head) is not { Success: true } refresh)
            return null;
        return (int.Parse(refresh.Groups["seconds"].Value), Of(System.Net.WebUtility.HtmlDecode(refresh.Groups["url"].Value)));
    }

    [GeneratedRegex("""<meta\s+http-equiv="refresh"\s+content="(?<seconds>\d+);url=(?<url>[^"]+)"\s*/?>""")]
    private static partial Regex MetaRefresh();
}
