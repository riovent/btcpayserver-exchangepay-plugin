using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide;

/// <summary>
/// Keeps the pages that the scenes of the user guide rendered. The guide's pictures are made from them:
/// scripts/guide-pictures.py lays each saved page out with BTCPay Server's own style sheets and writes
/// the picture. Nothing is written unless the environment variable EXCHANGEPAY_GUIDE_PICTURES names a
/// folder, so on every other run a scene is a test like any other.
/// </summary>
internal static class GuidePictures
{
    public const string Variable = "EXCHANGEPAY_GUIDE_PICTURES";

    private static readonly string? Folder = Environment.GetEnvironmentVariable(Variable);

    /// <param name="name">The picture's file name in docs/guide/assets/images, without ".png".</param>
    /// <param name="page">The page as the plugin rendered it.</param>
    /// <param name="only">CSS selectors, separated by " | ": the picture shows these parts and nothing else.</param>
    /// <param name="drop">CSS selectors, separated by " | ", of parts the picture leaves out.</param>
    /// <param name="width">The width of the page's content in CSS pixels, 960 when nothing is given.</param>
    /// <param name="frame">
    /// "page" (the default), "menu" for BTCPay Server's side menu, "bare" for the markup alone, "checkout"
    /// for the plugin's part of the checkout, which Vue renders from the saved partial and data.
    /// </param>
    public static void Save(string name, RenderedView page, string? only = null, string? drop = null, int? width = null, string? frame = null) =>
        Save(name, page.Html, only, drop, width, frame);

    public static void Save(string name, string html, string? only = null, string? drop = null, int? width = null, string? frame = null)
    {
        Assert.Matches("^[a-z0-9-]+$", name);
        Assert.False(string.IsNullOrWhiteSpace(html));
        if (string.IsNullOrWhiteSpace(Folder))
            return;
        var choices = new List<string>();
        if (only is not null)
            choices.Add("only=" + only);
        if (drop is not null)
            choices.Add("drop=" + drop);
        if (width is not null)
            choices.Add("width=" + width);
        if (frame is not null)
            choices.Add("frame=" + frame);
        Assert.DoesNotContain(choices, c => c.Contains("--", StringComparison.Ordinal) || c.Contains(';', StringComparison.Ordinal));
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, name + ".html"), $"<!-- picture: {string.Join("; ", choices)} -->\n{html}");
    }
}
