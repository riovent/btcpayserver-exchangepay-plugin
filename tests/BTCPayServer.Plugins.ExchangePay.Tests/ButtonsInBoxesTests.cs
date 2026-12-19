using AngleSharp.Html.Parser;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A button inside one of BTCPay Server's coloured boxes (an "alert") needs a ground of its own. An outlined
/// button has none and takes its colour from the theme, so inside a box of that colour its writing and its
/// edge are the colour of the box and nobody sees it: red on red, green on green. Version 2.5.0 had the two
/// decisions of a payout withdrawal that went nowhere as such buttons. This test reads the views.
/// </summary>
public sealed class ButtonsInBoxesTests
{
    /// <summary>The kinds of button that bring their own ground and can be read on every box.</summary>
    private static readonly string[] WithGround = ["btn-primary", "btn-light"];

    [Fact]
    public void Every_button_inside_a_coloured_box_has_a_ground_of_its_own()
    {
        var views = RepositoryFiles.PathOf("src", "BTCPayServer.Plugins.ExchangePay", "Views");
        var parser = new HtmlParser();
        var inBoxes = 0;
        var unseen = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories))
        {
            var document = parser.ParseDocument(File.ReadAllText(file));
            foreach (var box in document.QuerySelectorAll("[class*='alert-']"))
            foreach (var button in box.QuerySelectorAll(".btn"))
            {
                inBoxes++;
                if (!WithGround.Any(button.ClassList.Contains))
                    unseen.Add($"{Path.GetFileName(file)}: a button \"{button.ClassName}\" inside \"{box.ClassName}\"");
            }
        }

        // The views do have buttons in boxes; a reading that finds none would prove nothing.
        Assert.True(inBoxes >= 5, $"Only {inBoxes} buttons were found inside boxes.");
        Assert.True(unseen.Count == 0, "Buttons without a ground of their own inside a coloured box:\n" + string.Join("\n", unseen));
    }
}
