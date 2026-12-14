using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the plugin adds to BTCPay Server's checkout page: the template of the component that asks the payer
/// for the network and then shows where to pay, and the texts it speaks with. The view is rendered the way
/// BTCPay Server renders it, with BTCPay Server's own view components. What the component does in a browser
/// is not run here: these tests read the template the browser is given.
/// </summary>
public sealed class CheckoutViewTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-checkout-view";
    private const string View = "/Views/Shared/ExchangePay/ExchangePayCheckout.cshtml";

    /// <summary>The view's two halves: the component's template and the script that registers it.</summary>
    private sealed record CheckoutView(RenderedView Template, string Script)
    {
        /// <summary>The part shown once a network is picked.</summary>
        public RenderedView Pay => Template.Part(".exchangepay-pay");

        /// <summary>The texts of the component, by their key.</summary>
        public JObject Strings
        {
            get
            {
                const string start = "const strings = ";
                var from = Script.IndexOf(start, StringComparison.Ordinal) + start.Length;
                return JObject.Parse(Script[from..Script.IndexOf(";\n", from, StringComparison.Ordinal)].Trim());
            }
        }

        /// <summary>The key of the text an element prints, when it prints nothing but one text.</summary>
        public static string? KeyOf(RenderedView element) =>
            System.Text.RegularExpressions.Regex.Match(element.Text, @"tx\('([a-z_]+)'").Groups[1] is { Success: true } key ? key.Value : null;
    }

    private async Task<CheckoutView> RenderAsync()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck,
            host.Assets, ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), new PlainLocalizer()), Store);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), View,
            new CheckoutModel(), partial: true);

        // A browser keeps what stands in a template out of the page, and so does the parser: the template is read alone.
        var html = page.Html;
        // BTCPay Server gives every script of a page its nonce, so the tag is not bare.
        var script = html.IndexOf("<script", StringComparison.Ordinal);
        var open = html.IndexOf('>', html.IndexOf("<template id=", StringComparison.Ordinal)) + 1;
        var close = html.LastIndexOf("</template>", script, StringComparison.Ordinal);
        // The same holds for the groupings inside it, which Vue takes away when it renders: they are read as plain groups.
        var template = html[open..close].Replace("<template", "<div data-group").Replace("</template>", "</div>");
        return new CheckoutView(new RenderedView(template), html[script..]);
    }

    [Fact]
    public async Task The_warning_that_a_memo_or_tag_is_needed_stands_before_the_QR_code_and_the_address()
    {
        var view = await RenderAsync();

        // A transfer to the address alone is not credited, and the QR code holds the address alone: the payer
        // has to have read the warning before the code can be scanned or the address copied.
        var order = ClassesInOrder(view.Pay);
        var warning = First(order, "exchangepay-memo-warning");
        Assert.True(warning < First(order, "qr-container"));
        Assert.True(First(order, "qr-container") < First(order, "exchangepay-memo"));
        // Shown whenever the exchange gave a memo or tag with the address, and as an alert.
        Assert.Equal("selected.memo", view.Pay.Attribute(".exchangepay-memo-warning", "v-if"));
        Assert.Equal("selected.memo", view.Pay.Attribute(".exchangepay-memo", "v-if"));
        Assert.Contains("alert-danger", view.Pay.Attribute(".exchangepay-memo-warning", "class"));
        Assert.Equal("alert", view.Pay.Attribute(".exchangepay-memo-warning", "role"));
        Assert.Equal("{{ tx('memo_required') }} {{ tx('memo_qr') }}", view.Pay.TextOf(".exchangepay-memo-warning"));
        Assert.Equal("Send to this address only together with the memo or tag below it. A transfer without the memo or tag is not credited and can be lost.",
            view.Strings.Value<string>("memo_required"));
        Assert.Equal("The QR code holds the address only. Enter the memo or tag yourself.", view.Strings.Value<string>("memo_qr"));
        // The memo or tag is the next thing after the address.
        var fields = view.Pay.Parts(".qr-container ~ .input-group");
        Assert.Equal(2, fields.Count);
        Assert.Contains("exchangepay-memo", fields[1].Attribute("class"));
    }

    [Fact]
    public async Task What_the_payer_copies_is_shown_and_copied_the_way_BTCPay_Server_s_checkout_does_it()
    {
        var view = await RenderAsync();

        // BTCPay Server's component for long texts: the text for the eye, and a button that copies all of it.
        foreach (var (field, text) in new[] { ("#ExchangePayAmount", "plainDue"), ("#ExchangePayAddress", "selected.address"), ("#ExchangePayMemo", "selected.memo") })
        {
            var shown = view.Pay.Part(field).Parts(".truncate-center");
            Assert.NotEmpty(shown);
            Assert.All(shown, component =>
            {
                Assert.Equal(text, component.Attribute(":data-text"));
                Assert.Contains("form-control-plaintext", component.Attribute("class"));
                Assert.Equal(text, component.Attribute("button.clipboard-button", ":data-clipboard"));
                Assert.True(component.Has("button.clipboard-button svg.icon-actions-copy"));
            });
            // The label floats over it as it does over BTCPay Server's address.
            Assert.Equal("form-floating", view.Pay.Attribute(field, "class"));
            Assert.Equal(1, view.Pay.Part(field).Count("label"));
        }
        Assert.False(view.Pay.Has("input"));

        // The elastic form of the component shows of a text of up to 30 characters only a part, with no sign
        // that something is left out. An address that long or shorter (an account name on some networks) is
        // shown by the plain form, which shows it whole; so are the amount and the memo.
        var address = view.Pay.Part("#ExchangePayAddress").Parts("[data-group]");
        Assert.Equal(2, address.Count);
        Assert.Equal("selected.address.length > 30", address[0].Attribute("v-if"));
        Assert.Contains("truncate-center--elastic", address[0].Attribute(".truncate-center", "class"));
        Assert.Equal("selected.address.slice(-15)", address[0].Attribute(".truncate-center-end", "v-text"));
        Assert.NotNull(address[1].Attribute("v-else"));
        foreach (var plain in new[] { address[1].Part(".truncate-center"), view.Pay.Part("#ExchangePayAmount .truncate-center"), view.Pay.Part("#ExchangePayMemo .truncate-center") })
        {
            Assert.DoesNotContain("truncate-center--elastic", plain.Attribute("class"));
            var text = plain.Attribute(":data-text");
            Assert.Equal($"{text}.length > 2 * 15 ? {text}.slice(0, 15) + '…' : {text}", plain.Attribute(".truncate-center-start", "v-text"));
        }
    }

    [Fact]
    public async Task A_click_on_the_QR_code_copies_the_address_and_leaves_the_code_in_place()
    {
        var view = await RenderAsync();

        var code = view.Pay.Part(".qr-container");
        Assert.Equal("selected.address", code.Attribute(":data-qr-value"));
        Assert.Equal("selected.address", code.Attribute(":data-clipboard"));
        // BTCPay Server's copy script says "copied" in the element it is pointed to. Pointed to none, it
        // takes the clicked element itself: it would put its word in the place of the QR code.
        var confirm = code.Attribute("data-clipboard-confirm-element");
        Assert.NotNull(confirm);
        // It is pointed to the copy button of the address, whichever form the address is shown in.
        var selector = confirm.Replace("[data-clipboard]", "button.clipboard-button");
        var buttons = view.Pay.Parts(selector);
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, button =>
        {
            Assert.Equal("selected.address", button.Attribute(":data-clipboard"));
            // The script swaps this icon for a check mark and back, and leaves everything else alone.
            Assert.True(button.Has("svg.icon-actions-copy"));
        });
        // One of the two is on the page at a time.
        Assert.Equal(["selected.address.length > 30", null], view.Pay.Part("#ExchangePayAddress").Parts("[data-group]").Select(g => g.Attribute("v-if")));
    }

    [Fact]
    public async Task Without_the_memo_a_network_needs_no_address_is_shown_and_the_payer_is_told_what_can_be_done()
    {
        var view = await RenderAsync();

        // Neither the QR code nor the address is on the page then: they stand in the other branch.
        var missing = view.Pay.Part(".exchangepay-memo-missing");
        var branches = view.Pay.Parts("[data-group]").Where(g => g.Has(".exchangepay-memo-missing") || g.Has(".qr-container")).ToList();
        Assert.Equal(2, branches.Count);
        Assert.Equal("memoMissing", branches[0].Attribute("v-if"));
        Assert.True(branches[0].Has(".exchangepay-memo-missing"));
        Assert.False(branches[0].Has(".qr-container, .truncate-center"));
        Assert.NotNull(branches[1].Attribute("v-else"));
        Assert.True(branches[1].Has(".qr-container"));

        // The payer is sent to another network only where there is one to go to: under the very condition
        // that shows the button for it.
        var change = view.Pay.Parts("button").Single(button => button.Attribute("v-on:click") == "choose");
        Assert.Equal("networks.length > 1", change.Attribute("v-if"));
        Assert.Equal("{{ tx(networks.length > 1 ? 'memo_missing' : 'memo_missing_only') }}", missing.Text);
        Assert.Equal("This network needs a memo or tag, but none is available right now. Please choose another network.",
            view.Strings.Value<string>("memo_missing"));
        Assert.Equal("This network needs a memo or tag, but none is available right now. Please use another payment method or contact the store.",
            view.Strings.Value<string>("memo_missing_only"));
    }

    [Fact]
    public async Task A_payer_whose_address_the_server_took_back_is_told_not_to_use_it()
    {
        var view = await RenderAsync();

        // The network list comes back when the claim behind the address is gone. Without a word the payer
        // may still send to the address copied a minute ago, which no longer belongs to this invoice.
        var picker = view.Template.Part(".exchangepay-networks");
        var order = ClassesInOrder(picker);
        Assert.True(First(order, "exchangepay-withdrawn") < First(order, "list-group"));
        Assert.Equal("withdrawn", picker.Attribute(".exchangepay-withdrawn", "v-if"));
        Assert.Equal("alert", picker.Attribute(".exchangepay-withdrawn", "role"));
        Assert.Equal("{{ tx('withdrawn') }}", picker.TextOf(".exchangepay-withdrawn"));
        Assert.Equal("The address and the amount shown before are no longer reserved for this invoice. Do not send to them. Pick the network again to see where to pay.",
            view.Strings.Value<string>("withdrawn"));
        // The component keeps the fact, sets it when a model with an address is followed by one without,
        // and drops it when the payer has a new address or moves to another payment method.
        Assert.Matches(@"data \(\) \{\s*return \{[^}]*\bwithdrawn: false\b", view.Script);
        Assert.Matches(@"selected\(before\) && !selected\(now\)\) \{[^}]*this\.withdrawn = true;", view.Script);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(view.Script, @"this\.withdrawn = false;").Count);
    }

    [Fact]
    public async Task What_the_page_is_given_by_the_server_is_printed_as_text_and_never_as_markup()
    {
        var view = await RenderAsync();

        // A network's name comes from an exchange, an address and a memo too, an answer of the endpoint
        // from the server: Vue prints what stands between braces or in v-text as text. Nothing is bound as markup.
        Assert.DoesNotContain("v-html", view.Template.Html);
        Assert.DoesNotContain("innerHTML", view.Script);
        Assert.DoesNotContain("document.write", view.Script);
        // The texts of the component reach the script as data, not as script.
        Assert.Equal("Which network will you send {0} on?", view.Strings.Value<string>("pick_title"));
    }

    /// <summary>The classes of the elements of a part, in the order a payer meets them.</summary>
    private static List<string> ClassesInOrder(RenderedView part) => part.Parts("[class]").Select(element => element.Attribute("class")!).ToList();

    private static int First(List<string> classes, string name)
    {
        var index = classes.FindIndex(c => c.Split(' ').Contains(name));
        Assert.True(index >= 0, $"Nothing has the class \"{name}\".");
        return index;
    }
}
