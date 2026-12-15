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

    /// <summary>The view's parts: the component's template, the script that registers it and the styles of its network list.</summary>
    private sealed record CheckoutView(RenderedView Template, string Script, string Style)
    {
        /// <summary>The part that asks for the network.</summary>
        public RenderedView Picker => Template.Part(".exchangepay-networks");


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
        // The styles stand before the template, not in it: Vue leaves a style block of a template out of the page.
        var style = html[(html.IndexOf("<style>", StringComparison.Ordinal) + "<style>".Length)..html.IndexOf("</style>", StringComparison.Ordinal)];
        Assert.True(html.IndexOf("</style>", StringComparison.Ordinal) < html.IndexOf("<template id=", StringComparison.Ordinal));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, "<style").Count);
        return new CheckoutView(new RenderedView(template), html[script..], style);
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

    [Fact]
    public async Task A_long_list_of_networks_gets_a_search_field_that_a_phone_handles_well()
    {
        var view = await RenderAsync();

        // An exchange can offer a dozen networks and more for one asset. Up to six are seen at once and need
        // no search; a longer list gets the field, between the question and the list.
        Assert.Contains("const shortList = 6;", view.Script);
        Assert.Matches(@"searchable \(\) \{\s*return this\.networks\.length > shortList;\s*\}", view.Script);
        var search = view.Picker.Part(".exchangepay-search");
        Assert.Equal("searchable", search.Attribute("v-if"));
        Assert.Equal(["ExchangePayNetworksTitle", "exchangepay-search", "exchangepay-match-count", "exchangepay-list", "exchangepay-no-match"],
            view.Picker.Parts("h6, .exchangepay-search, .exchangepay-match-count, .exchangepay-list, .exchangepay-no-match")
                .Select(part => part.Attribute("id") ?? part.Attribute("class")!.Split(' ').First(c => c.StartsWith("exchangepay-", StringComparison.Ordinal))));

        var field = search.Part("input");
        Assert.Equal("search", field.Attribute("type"));
        Assert.Contains("form-control", field.Attribute("class")!.Split(' '));
        // The field is not focused by itself: a phone would put its keyboard over the list before the payer has seen it.
        Assert.Null(field.Attribute("autofocus"));
        Assert.DoesNotContain("mounted", view.Script);
        // A phone's keyboard does not correct, capitalise or complete the name of a network, and offers no saved texts.
        Assert.Equal(("off", "none", "off", "false", "search"), (field.Attribute("autocomplete"), field.Attribute("autocapitalize"),
            field.Attribute("autocorrect"), field.Attribute("spellcheck"), field.Attribute("enterkeyhint")));
        Assert.Equal("40", field.Attribute("maxlength"));
        // A phone zooms the page into a field whose text is smaller than 16px, and a finger needs 44px to hit it.
        var fieldStyle = Declarations(view.Style, ".exchangepay-networks .exchangepay-search-field");
        Assert.Equal("max(1rem, 16px)", fieldStyle["font-size"]);
        Assert.Equal("2.75rem", fieldStyle["min-height"]);

        // The field has a name for who does not see it, and says in itself how many networks there are.
        Assert.Equal("ExchangePayNetworkSearch", field.Attribute("id"));
        Assert.Equal("ExchangePayNetworkSearch", search.Attribute("label", "for"));
        Assert.Contains("visually-hidden", search.Attribute("label", "class"));
        Assert.Equal("{{ tx('search_networks', [networks.length]) }}", search.TextOf("label"));
        Assert.Equal("tx('search_networks', [networks.length])", field.Attribute(":placeholder"));
        Assert.Equal("Search {0} networks", view.Strings.Value<string>("search_networks"));
        // The icon beside it is an ornament.
        Assert.Equal("true", search.Attribute(".exchangepay-search-icon", "aria-hidden"));
        Assert.True(search.Has(".exchangepay-search-icon svg.icon-actions-search"));

        // The list follows every letter. Vue's v-model would wait for the end of a word on keyboards that compose words.
        Assert.Equal("query", field.Attribute(":value"));
        Assert.Equal("query = $event.target.value", field.Attribute("v-on:input"));
        Assert.Null(field.Attribute("v-model"));
        Assert.Matches(@"data \(\) \{\s*return \{[^}]*\bquery: ''", view.Script);

        // One button empties the field, the same in every browser, and puts the payer back into the field.
        var clear = search.Part("button");
        Assert.Equal(("button", "query", "clearSearch"), (clear.Attribute("type"), clear.Attribute("v-if"), clear.Attribute("v-on:click")));
        Assert.Equal(("tx('clear_search')", "tx('clear_search')"), (clear.Attribute(":aria-label"), clear.Attribute(":title")));
        Assert.True(clear.Has("svg.icon-cross"));
        Assert.Equal("Clear the search", view.Strings.Value<string>("clear_search"));
        Assert.Equal("none", Declarations(view.Style, ".exchangepay-networks .exchangepay-search-field::-webkit-search-cancel-button")["display"]);
        Assert.Equal("2.75rem", Declarations(view.Style, ".exchangepay-networks .exchangepay-search-clear")["width"]);
        Assert.Matches(@"clearSearch \(\) \{\s*this\.query = '';[^}]*this\.\$refs\.search\.focus\(\);", view.Script);
    }

    [Fact]
    public async Task What_the_payer_types_is_compared_with_the_names_and_the_ids_of_the_networks_forgivingly()
    {
        var view = await RenderAsync();

        // "BEP 20", "bep-20" and "bep20" are one: case, accents, spaces and punctuation do not count.
        Assert.Contains(@"const plain = text => (text == null ? '' : String(text)).toLowerCase().normalize('NFKD').replace(/\u0131/g, 'i').replace(/[^\p{L}\p{N}]+/gu, '');", view.Script);
        // Every word that was typed has to be found, in the name ("Tron (TRC20)") or in the id ("tron").
        Assert.Matches(@"terms \(\) \{\s*return this\.searchable \? this\.query\.split\(/\\s\+/\)\.map\(plain\)\.filter\(term => term\) : \[\];\s*\}", view.Script);
        Assert.Matches(@"matches \(\) \{[^}]*if \(!terms\.length\) return this\.ordered;\s*return this\.ordered\.filter\(n => \{\s*const name = plain\(n\.name\), id = plain\(n\.id\);\s*return terms\.every\(term => name\.includes\(term\) \|\| id\.includes\(term\)\);",
            view.Script);
        // The rows of the list are what is left.
        Assert.All(view.Picker.Parts(".exchangepay-list > button"), row => Assert.Equal("n in matches", row.Attribute("v-for")));

        // Enter chooses only where nothing can be mistaken: when one network is left. With several left it
        // moves on to the list, and the Enter that ends a composed word chooses nothing. Escape empties the field.
        var field = view.Picker.Part(".exchangepay-search input");
        Assert.Equal("searchEnter", field.Attribute("v-on:keydown.enter.prevent"));
        Assert.Equal("query = ''", field.Attribute("v-on:keydown.esc"));
        Assert.Matches(@"searchEnter \(event\) \{[^}]*if \(event && event\.isComposing\) return;[^}]*if \(this\.matches\.length === 1\) this\.pick\(this\.matches\[0\]\.id\);\s*else if \(this\.\$refs\.list\) this\.\$refs\.list\.focus\(\);\s*\}",
            view.Script);
    }

    [Fact]
    public async Task The_networks_are_buttons_in_a_list_that_stops_growing_and_scrolls_instead()
    {
        var view = await RenderAsync();

        var list = view.Picker.Part(".exchangepay-list");
        Assert.Equal("matches.length", list.Attribute("v-if"));
        Assert.Contains("list-group", list.Attribute("class")!.Split(' '));
        // The list is named by the question above it, and can be given the focus without being a stop of the Tab key.
        Assert.Equal(("group", "ExchangePayNetworksTitle", "-1"), (list.Attribute("role"), list.Attribute("aria-labelledby"), list.Attribute("tabindex")));
        Assert.Equal("{{ tx('pick_title', [info.asset]) }}", view.Picker.TextOf("#ExchangePayNetworksTitle"));

        // Only the long list, the one with the search, is held to a height: about five rows and a half, less on a low screen.
        Assert.Equal("{ 'exchangepay-list-bounded': searchable }", list.Attribute(":class"));
        var bounded = Declarations(view.Style, ".exchangepay-networks .exchangepay-list-bounded");
        Assert.Equal("min(15.3125rem, 55vh)", bounded["max-height"]);
        Assert.Equal(("auto", "touch", "contain"), (bounded["overflow-y"], bounded["-webkit-overflow-scrolling"], bounded["overscroll-behavior"]));
        Assert.False(Declarations(view.Style, ".exchangepay-networks .exchangepay-list").ContainsKey("max-height"));

        // A row is a button of the whole width that a finger can hit, off while a pick is on its way.
        var row = list.Part("button");
        Assert.Equal(("button", "n in matches", "n.id", "busy", "pick(n.id)"),
            (row.Attribute("type"), row.Attribute("v-for"), row.Attribute(":key"), row.Attribute(":disabled"), row.Attribute("v-on:click")));
        Assert.Equal(["list-group-item", "list-group-item-action", "exchangepay-network"], row.Attribute("class")!.Split(' '));
        var rowStyle = Declarations(view.Style, ".exchangepay-networks .exchangepay-network");
        Assert.Equal(("2.75rem", "flex", "0 0 auto", "start"), (rowStyle["min-height"], rowStyle["display"], rowStyle["flex"], rowStyle["text-align"]));
        // Rows are reached with the Tab key and show where the focus is.
        Assert.Null(row.Attribute("tabindex"));
        Assert.Contains(".exchangepay-networks .exchangepay-network:focus-visible", Rules(view.Style).Where(rule => rule.Declarations.ContainsKey("outline")).SelectMany(rule => rule.Selectors));
        // The list cuts off what a row draws outside itself, so the ring of the focus is drawn inside the row.
        Assert.Equal("-2px", Declarations(view.Style, ".exchangepay-networks .exchangepay-network:focus-visible")["outline-offset"]);

        // The name stands first and alone on its line; the notes stand under it, smaller, and take the room
        // they need: neither squeezes the other on a narrow screen.
        Assert.Equal("{{ n.name }}", row.TextOf(".exchangepay-network-name"));
        // Names are Latin and often end in a bracket: kept apart from a right-to-left text around them, the bracket stays in its place.
        Assert.Equal("{{ n.name }}", row.TextOf(".exchangepay-network-name > bdi"));
        Assert.Contains("fw-semibold", row.Attribute(".exchangepay-network-name", "class"));
        var notes = row.Part(".exchangepay-network-notes");
        Assert.Equal("n.minDeposit || n.memoRequired", notes.Attribute("v-if"));
        Assert.Contains("small", notes.Attribute("class")!.Split(' '));
        Assert.Equal([("n.minDeposit", "{{ tx('min_deposit', [n.minDeposit, info.asset]) }}"), ("n.memoRequired", "{{ tx('needs_memo') }}")],
            notes.Parts("span").Select(note => (note.Attribute("v-if")!, note.Text)));
        Assert.Equal("block", Declarations(view.Style, ".exchangepay-networks .exchangepay-network-name")["display"]);
        Assert.Equal("wrap", Declarations(view.Style, ".exchangepay-networks .exchangepay-network-notes")["flex-wrap"]);
        var text = Declarations(view.Style, ".exchangepay-networks .exchangepay-network-text");
        Assert.Equal(("0", "break-word"), (text["min-width"], text["overflow-wrap"]));
        Assert.Equal("Minimum {0} {1}", view.Strings.Value<string>("min_deposit"));
        Assert.Equal("Needs a memo or tag", view.Strings.Value<string>("needs_memo"));
    }

    [Fact]
    public async Task The_network_in_use_is_marked_and_stands_first_in_a_list_that_scrolls()
    {
        var view = await RenderAsync();

        var row = view.Picker.Part(".exchangepay-list > button");
        Assert.Matches(@"current \(network\) \{\s*return !!this\.selected && this\.selected\.networkId === network\.id;\s*\}", view.Script);
        // Marked for the eye and for who does not see it. A row is no switch: it is not said to be pressed.
        Assert.Equal("{ active: current(n) }", row.Attribute(":class"));
        Assert.Equal("current(n) ? 'true' : null", row.Attribute(":aria-current"));
        Assert.Null(row.Attribute(":aria-pressed"));
        var check = row.Part(".exchangepay-network-check");
        Assert.Equal(("current(n)", "true"), (check.Attribute("v-if"), check.Attribute("aria-hidden")));
        Assert.True(check.Has("svg.icon-checkmark"));
        // The payment box around the picker sets its icons to 64px. The mark names its own size, a line of the name,
        // so the row of the network in use is as high as every other row.
        Assert.Equal("1.125rem", Declarations(view.Style, ".exchangepay-networks .exchangepay-network-check .icon")["--icon-size"]);
        // A mark that is scrolled out of sight marks nothing: in the list that scrolls the network in use is the first row.
        Assert.Matches(@"ordered \(\) \{[^}]*const first = this\.searchable \? this\.networks\.filter\(n => this\.current\(n\)\) : \[\];\s*return first\.concat\(this\.networks\.filter\(n => !first\.includes\(n\)\)\);\s*\}",
            view.Script);
        // Keeping it stays one button under the list.
        var keep = view.Picker.Parts("button").Single(button => button.Text == "{{ tx('keep_network', [selected.networkName]) }}");
        Assert.Equal(("selected", "busy", "choosing = false"), (keep.Attribute("v-if"), keep.Attribute(":disabled"), keep.Attribute("v-on:click")));
    }

    [Fact]
    public async Task No_icon_of_the_picker_takes_the_size_the_payment_box_sets_for_its_own_icons()
    {
        var view = await RenderAsync();

        // The payment box sets its icons to 64px, for the mark in the QR code. Each icon the picker draws names
        // its size itself: none is left to what it inherits.
        var sized = Rules(view.Style).Where(rule => rule.Declarations.ContainsKey("--icon-size")).SelectMany(rule => rule.Selectors).ToList();
        var icons = view.Picker.Parts("svg.icon").ToList();
        Assert.Equal(3, icons.Count);
        foreach (var holder in new[] { ".exchangepay-search-icon", ".exchangepay-search-clear", ".exchangepay-network-check" })
        {
            Assert.True(view.Picker.Part(holder).Has("svg.icon"), holder);
            Assert.Contains($".exchangepay-networks {holder} .icon", sized);
        }
        foreach (var selector in sized)
        {
            var size = Declarations(view.Style, selector)["--icon-size"];
            Assert.EndsWith("rem", size);
            Assert.InRange(decimal.Parse(size[..^3], System.Globalization.CultureInfo.InvariantCulture), 0.5m, 1.5m);
        }
    }

    [Fact]
    public async Task A_search_that_finds_no_network_says_so_and_offers_the_whole_list_again()
    {
        var view = await RenderAsync();

        // In the place of the list, and only when there are networks at all.
        var none = view.Picker.Part(".exchangepay-list + .exchangepay-no-match");
        Assert.Equal("networks.length", none.Attribute("v-else-if"));
        // What was typed is printed as text.
        Assert.Equal("{{ tx('no_match', [query.trim()]) }}", none.TextOf("p"));
        Assert.Equal("No network matches \u201c{0}\u201d.", view.Strings.Value<string>("no_match"));
        var all = none.Part("button");
        Assert.Equal(("button", "showAll", "{{ tx('show_all') }}"), (all.Attribute("type"), all.Attribute("v-on:click"), all.Text));
        Assert.Equal("Show all networks", view.Strings.Value<string>("show_all"));
        // The button goes away with the search. The payer is put on the list that was asked for, not into the
        // field, which would bring a phone's keyboard up over it.
        Assert.Matches(@"showAll \(\) \{\s*this\.query = '';[^}]*this\.\$refs\.list\.focus\(\);", view.Script);
        Assert.Equal("list", view.Picker.Attribute(".exchangepay-list", "ref"));
        Assert.Equal("search", view.Picker.Attribute(".exchangepay-search input", "ref"));
        // Something typed without a space in it still stays inside the narrow column.
        Assert.Equal("break-word", Declarations(view.Style, ".exchangepay-networks .exchangepay-no-match")["overflow-wrap"]);
    }

    [Fact]
    public async Task A_payer_who_does_not_see_the_list_shrink_hears_how_many_networks_are_left()
    {
        var view = await RenderAsync();

        var count = view.Picker.Part(".exchangepay-match-count");
        // There before anything is typed, so that a screen reader watches it, and with no words until then.
        Assert.Equal(("searchable", "status", "polite"), (count.Attribute("v-if"), count.Attribute("role"), count.Attribute("aria-live")));
        Assert.Contains("visually-hidden", count.Attribute("class")!.Split(' '));
        Assert.Equal("{{ matchCount }}", count.Text);
        Assert.Matches(@"matchCount \(\) \{\s*return this\.terms\.length \? this\.tx\('match_count', \[this\.matches\.length, this\.networks\.length\]\) : '';\s*\}", view.Script);
        Assert.Equal("{0} of {1} networks", view.Strings.Value<string>("match_count"));
    }

    [Fact]
    public async Task The_search_is_empty_whenever_the_list_of_networks_comes_up()
    {
        var view = await RenderAsync();

        // When the payer asks for the list again.
        Assert.Matches(@"choose \(\) \{\s*this\.error = null;\s*this\.query = '';\s*this\.choosing = true;\s*\}", view.Script);
        // Whenever the list comes or goes otherwise: after a pick, when the network is kept, and when the server takes the address back.
        Assert.Matches(@"watch: \{[\s\S]*\bpicking \(\) \{\s*this\.query = '';\s*\}\s*\},\s*methods:", view.Script);
        // When the payer moves to another payment method, which the same component may show.
        Assert.Matches(@"now\.paymentMethodId !== before\.paymentMethodId\) \{[^}]*this\.query = '';", view.Script);
        // A search that no field shows narrows nothing: a list too short for the field is always whole.
        Assert.Contains("return this.searchable ? this.query.split(", view.Script);
    }

    [Fact]
    public async Task The_styles_of_the_network_list_stay_inside_the_component_and_follow_the_theme_and_the_direction_of_the_text()
    {
        var view = await RenderAsync();

        var rules = Rules(view.Style);
        Assert.True(rules.Count > 10);
        // Every rule stands under the component's own class: none reaches BTCPay Server's page around it.
        Assert.All(rules.SelectMany(rule => rule.Selectors), selector => Assert.StartsWith(".exchangepay-networks .exchangepay-", selector));
        var css = string.Join("\n", rules.SelectMany(rule => rule.Declarations.Select(d => $"{d.Key}: {d.Value};")));
        Assert.DoesNotContain("!important", css);
        Assert.DoesNotContain("@", view.Style);

        // Every colour is the theme's, so the light theme, the dark theme and a store's own colours are followed.
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|\brgba?\(|\bhsla?\(", css);
        var coloured = rules.SelectMany(rule => rule.Declarations)
            .Where(d => d.Key is "color" or "background" or "background-color" or "border-color" or "outline-color" || d.Value.Contains("solid") || d.Value.Contains("dashed")).ToList();
        Assert.True(coloured.Count >= 5);
        Assert.All(coloured, d => Assert.Matches(@"^none$|var\(--btcpay-[a-z-]+\)$", d.Value));

        // Sides are named by the direction of the text, so a right-to-left language mirrors the picker.
        Assert.DoesNotMatch(@"\b(margin|padding|border)-(left|right)\b|\b(left|right)\s*:|text-align:\s*(left|right)|\bfloat\b", css);
        Assert.Contains("padding-inline-start", css);
        Assert.Contains("inset-inline-end", css);
        // No width is fixed in pixels: the picker takes the width of the column, from a small phone to a desktop.
        Assert.DoesNotMatch(@"\bwidth:\s*[\d.]+px", css);
    }

    /// <summary>A rule of a style sheet: what it selects and what it declares. A later declaration of a property replaces an earlier one.</summary>
    private sealed record StyleRule(IReadOnlyList<string> Selectors, IReadOnlyDictionary<string, string> Declarations);

    private static List<StyleRule> Rules(string style)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(style, @"/\*[\s\S]*?\*/", "");
        return System.Text.RegularExpressions.Regex.Matches(plain, @"([^{}]+)\{([^{}]*)\}").Select(rule =>
        {
            var declarations = new Dictionary<string, string>();
            foreach (var declaration in rule.Groups[2].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = declaration.IndexOf(':');
                declarations[declaration[..colon].Trim()] = declaration[(colon + 1)..].Trim();
            }
            return new StyleRule(rule.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries), declarations);
        }).ToList();
    }

    /// <summary>What the style sheet declares for exactly this selector.</summary>
    private static Dictionary<string, string> Declarations(string style, string selector)
    {
        var found = Rules(style).Where(rule => rule.Selectors.Contains(selector)).ToList();
        Assert.True(found.Count > 0, $"No rule selects \"{selector}\".");
        return found.SelectMany(rule => rule.Declarations).GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.Last().Value);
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
