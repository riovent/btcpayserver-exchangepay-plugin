using System.Xml.Linq;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Payments;
using Microsoft.AspNetCore.Http;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The image of the plugin's payment methods. BTCPay Server draws it next to the status of an invoice that
/// was paid this way, on the list of invoices and on the invoice's page, and in the middle of the checkout's
/// QR code. It is the plugin's own mark.
/// </summary>
public sealed class PaymentMethodImageTests
{
    private const string Start = "data:image/svg+xml,";

    /// <summary>The repository's folder: the first one above the tests' output that holds the solution.</summary>
    private static string Repository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "ExchangePay.slnx")))
                return folder.FullName;
        }
        throw new Xunit.Sdk.XunitException($"No folder above {AppContext.BaseDirectory} holds ExchangePay.slnx.");
    }

    private static XDocument Drawing() =>
        XDocument.Parse(Uri.UnescapeDataString(ExchangePayCheckoutModelExtension.Icon[Start.Length..]));

    [Fact]
    public void The_image_is_the_drawing_of_the_plugin_s_logo()
    {
        Assert.StartsWith(Start, ExchangePayCheckoutModelExtension.Icon, StringComparison.Ordinal);

        var logo = XDocument.Load(Path.Combine(Repository(), "docs", "images", "exchangepay-logo.svg"));

        // Element for element and attribute for attribute: a change to the logo's file has to be made here too.
        Assert.True(XNode.DeepEquals(logo.Root, Drawing().Root),
            $"The image differs from docs/images/exchangepay-logo.svg. The image:\n{Drawing().Root}\nThe logo:\n{logo.Root}");
    }

    [Fact]
    public void The_image_is_square_and_names_the_plugin()
    {
        var svg = Drawing().Root!;
        XNamespace ns = "http://www.w3.org/2000/svg";

        Assert.Equal(ns + "svg", svg.Name);
        // BTCPay Server gives the image a height on the list and a width in the QR code; the other side follows
        // from the drawing's own shape.
        Assert.Equal("0 0 512 512", svg.Attribute("viewBox")?.Value);
        Assert.Equal("ExchangePay", svg.Element(ns + "title")?.Value);
        // One point of the checkout and one for each of three accounts.
        Assert.Equal(4, svg.Elements(ns + "circle").Count());
    }

    [Fact]
    public void The_image_can_stand_in_an_attribute_of_a_page_as_it_is()
    {
        var image = ExchangePayCheckoutModelExtension.Icon;

        // A double quote would end the attribute, an angle bracket could start markup, and what follows a
        // number sign is not part of an address. Each of them is written as its code.
        Assert.DoesNotContain('"', image);
        Assert.DoesNotContain('<', image);
        Assert.DoesNotContain('>', image);
        Assert.DoesNotContain('#', image);
        Assert.DoesNotContain('\n', image);
        Assert.DoesNotContain('\r', image);
        // The fill of the background is found by its name inside the image itself.
        Assert.Contains("url(%23c-bg)", image, StringComparison.Ordinal);
        // The pages hold it once for every invoice of a list, so it stays small.
        Assert.InRange(image.Length, 1, 1024);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/btcpay")]
    public void BTCPay_Server_leaves_the_image_as_it_is_wherever_the_server_is_mounted(string pathBase)
    {
        var request = new DefaultHttpContext().Request;
        request.PathBase = pathBase;

        // BTCPay Server passes the image of a payment method through this before it writes it into a page.
        Assert.Equal(ExchangePayCheckoutModelExtension.Icon, request.GetRelativePathOrAbsolute(ExchangePayCheckoutModelExtension.Icon));
    }

    [Fact]
    public void Every_asset_of_the_plugin_has_the_same_image_and_no_text_beside_it()
    {
        var assets = ExchangePayAssets.FromConfiguration(null).All;
        Assert.NotEmpty(assets);

        Assert.All(assets, asset =>
        {
            var extension = new ExchangePayCheckoutModelExtension(asset);
            Assert.Equal(ExchangePayCheckoutModelExtension.Icon, extension.Image);
            Assert.Equal("", extension.Badge);
        });
    }
}
