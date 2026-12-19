using System.Text.RegularExpressions;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide;

/// <summary>
/// The user guide under docs/guide says what each exchange supports, which assets and which networks the
/// plugin knows. Those parts are not written by hand: <see cref="GuidePages"/> makes them from the code,
/// and these tests fail when a file of the guide differs from what the code says today.
/// <para>
/// To write the files again after a change of the code, run this class once with the environment variable
/// EXCHANGEPAY_WRITE_GUIDE set to 1, and commit what changed.
/// </para>
/// </summary>
public sealed class GuideFromCodeTests
{
    private const string WriteSwitch = "EXCHANGEPAY_WRITE_GUIDE";

    private static string Guide => RepositoryFiles.PathOf("docs", "guide");

    private static string PathOf(string file) => Path.Combine([Guide, .. file.Split('/')]);

    [Fact]
    public void The_files_made_from_the_code_say_what_the_code_says()
    {
        var files = GuidePages.All();
        if (Environment.GetEnvironmentVariable(WriteSwitch) == "1")
        {
            foreach (var (file, text) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathOf(file))!);
                File.WriteAllText(PathOf(file), text);
            }
        }

        var differing = files.Where(file => !File.Exists(PathOf(file.Key)) || File.ReadAllText(PathOf(file.Key)) != file.Value)
            .Select(file => file.Key).ToList();
        Assert.True(differing.Count == 0,
            $"These files of docs/guide are made from the code and no longer say what the code says: {string.Join(", ", differing)}. " +
            $"Run this test class once with {WriteSwitch}=1 and commit what changed.");
    }

    [Fact]
    public void Every_exchange_has_its_page_and_no_page_is_left_of_an_exchange_that_is_gone()
    {
        var pages = Directory.GetFiles(PathOf("exchanges"), "*.md").Select(Path.GetFileNameWithoutExtension).Where(name => name != "index").Order(StringComparer.Ordinal);

        Assert.Equal(ExchangeRegistry.All.Select(exchange => exchange.Id).Order(StringComparer.Ordinal), pages);
    }

    [Fact]
    public void A_file_made_from_the_code_says_so_in_its_first_lines()
    {
        Assert.All(GuidePages.All(), file => Assert.Contains(GuidePages.Marker, file.Value, StringComparison.Ordinal));
        // The lists that pages include hold nothing before the mark; a page has its head first.
        Assert.All(GuidePages.All().Where(file => file.Key.StartsWith("_includes/", StringComparison.Ordinal)),
            file => Assert.StartsWith(GuidePages.Marker, file.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_setting_with_a_value_per_exchange_or_account_is_named_in_the_settings_pages()
    {
        // A page wraps its lines, so a name is looked for with any white space between its words.
        var pages = Regex.Replace(string.Join('\n', Directory.GetFiles(PathOf("settings"), "*.md").Select(File.ReadAllText)), @"\s+", " ");

        var missing = SettingCatalog.All.Select(setting => setting.Label).Where(label => !pages.Contains(label, StringComparison.Ordinal)).ToList();

        Assert.True(missing.Count == 0, "No page under docs/guide/settings names these settings by the name the plugin shows: " + string.Join("; ", missing));
    }

    [Fact]
    public void The_table_of_all_exchanges_has_a_line_for_every_site()
    {
        var table = GuidePages.All()["_includes/generated/exchanges.md"];

        var sites = ExchangeRegistry.All.Sum(exchange => exchange.Regions.Count);
        Assert.Equal(sites, table.Split('\n').Count(line => line.StartsWith("| [", StringComparison.Ordinal)));
        // Every site takes payments; what else it does is what the plugin's own check of the site says.
        Assert.All(ExchangeRegistry.All, exchange => Assert.All(GuidePages.Sites(exchange), site =>
        {
            Assert.True(!site.PaysPayouts || site.SendsOut, $"{exchange.Id} {site.Region.Id}");
            Assert.True(!site.Pushes || exchange.Push != PushSupport.None, $"{exchange.Id} {site.Region.Id}");
        }));
    }

    [Fact]
    public void Every_picture_a_page_names_lies_in_the_guide_and_no_picture_lies_there_unused()
    {
        var named = Directory.EnumerateFiles(Guide, "*.md", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != "README.md" && !file.Contains(Path.DirectorySeparatorChar + "_site" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), """include picture\.html file="([^"]+)" alt="([^"]*)" """)
                .Select(match => (File: Path.GetRelativePath(Guide, file), Picture: match.Groups[1].Value, Alt: match.Groups[2].Value)))
            .ToArray();
        Assert.NotEmpty(named);
        // A picture without words for a reader who cannot see it is half a picture.
        Assert.All(named, use => Assert.True(use.Alt.Length > 30, $"{use.File}: {use.Picture} has no alt text to speak of."));

        var pictures = Directory.EnumerateFiles(PathOf("assets/images")).Select(file => Path.GetFileName(file)!).ToHashSet(StringComparer.Ordinal);
        var missing = named.Where(use => !pictures.Contains(use.Picture)).Select(use => $"{use.File}: {use.Picture}").ToArray();
        Assert.True(missing.Length == 0, "Pages name pictures that are not in assets/images:\n" + string.Join("\n", missing));

        // The site's logo is named by the site's settings, not by a page.
        var unused = pictures.Except(named.Select(use => use.Picture)).Except(["exchangepay-logo.svg"]).ToArray();
        Assert.True(unused.Length == 0, "Pictures no page names: " + string.Join(", ", unused));
    }
}
