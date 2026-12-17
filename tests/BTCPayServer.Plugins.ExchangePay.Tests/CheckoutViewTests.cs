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
/// is not run here: these tests read the template the browser is given. The step that takes a gift card
/// has its tests in a file of its own.
/// </summary>
public sealed partial class CheckoutViewTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-checkout-view";
    private const string View = "/Views/Shared/ExchangePay/ExchangePayCheckout.cshtml";

    /// <summary>The view's parts: the component's template, the script that registers it and its styles.</summary>
    private sealed record CheckoutView(RenderedView Template, string Script, string Style)
    {
        /// <summary>The part that asks for the network.</summary>
        public RenderedView Picker => Template.Part(".exchangepay-networks");


        /// <summary>The part shown once a network is picked.</summary>
        public RenderedView Pay => Template.Part(".exchangepay-pay");

        /// <summary>The part that takes a gift card: the button that opens it and the step behind the button.</summary>
        public RenderedView Card => Template.Part(".exchangepay-card");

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
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), Store);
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
        Assert.Equal("{{ tx('pick_title', [assetLabel]) }}", view.Picker.TextOf("#ExchangePayNetworksTitle"));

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
        // Keeping it stays one button under the list, as high as a finger needs.
        var keep = view.Picker.Parts("button").Single(button => button.Text == "{{ tx('keep_network', [isolated(selected.networkName)]) }}");
        Assert.Equal(("selected", "busy", "keep"), (keep.Attribute("v-if"), keep.Attribute(":disabled"), keep.Attribute("v-on:click")));
        Assert.Contains("exchangepay-keep", keep.Attribute("class")!.Split(' '));
        Assert.Equal("2.75rem", Declarations(view.Style, ".exchangepay-networks .exchangepay-keep")["min-height"]);
        Assert.Equal("Keep {0}", view.Strings.Value<string>("keep_network"));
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
        Assert.Matches(@"choose \(\) \{\s*this\.error = null;\s*this\.failed = null;\s*this\.query = '';\s*this\.choosing = true;\s*this\.focusStep\(\);\s*\}", view.Script);
        // Whenever the list comes or goes otherwise: after a pick, when the network is kept, and when the server takes the address back.
        Assert.Matches(@"watch: \{[\s\S]*\bpicking \(\) \{\s*this\.query = '';\s*\}\s*\},\s*methods:", view.Script);
        // When the payer moves to another payment method, which the same component may show.
        Assert.Matches(@"now\.paymentMethodId !== before\.paymentMethodId\) \{[^}]*this\.query = '';", view.Script);
        // A search that no field shows narrows nothing: a list too short for the field is always whole.
        Assert.Contains("return this.searchable ? this.query.split(", view.Script);
    }

    [Fact]
    public async Task The_styles_stay_inside_the_component_and_follow_the_theme_and_the_direction_of_the_text()
    {
        var view = await RenderAsync();

        var rules = Rules(view.Style);
        Assert.True(rules.Count > 10);
        // Every rule stands under the class of one of the component's three steps and names an element of the
        // component there: none reaches BTCPay Server's page around it.
        Assert.All(rules.SelectMany(rule => rule.Selectors), selector => Assert.Matches(@"^\.exchangepay-(networks|pay|card) \.exchangepay-", selector));
        foreach (var step in new[] { "networks", "pay", "card" })
        {
            Assert.Contains(rules.SelectMany(rule => rule.Selectors), selector => selector.StartsWith($".exchangepay-{step} ", StringComparison.Ordinal));
            Assert.True(view.Template.Has($".exchangepay > .exchangepay-{step}"), step);
        }
        Assert.Equal(3, view.Template.Count(".exchangepay > *"));
        var css = string.Join("\n", rules.SelectMany(rule => rule.Declarations.Select(d => $"{d.Key}: {d.Value};")));
        Assert.DoesNotContain("!important", css);
        Assert.DoesNotContain("@", view.Style);

        // Every colour is the theme's, so the light theme, the dark theme and a store's own colours are followed.
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|\brgba?\(|\bhsla?\(", css);
        var coloured = rules.SelectMany(rule => rule.Declarations)
            .Where(d => d.Key is "color" or "background" or "background-color" or "border-color" or "outline-color" || d.Value.Contains("solid") || d.Value.Contains("dashed")).ToList();
        Assert.True(coloured.Count >= 5);
        Assert.All(coloured, d => Assert.Matches(@"^none$|var\(--btcpay-[a-z-]+\)$", d.Value));

        // Sides are named by the direction of the text, so a right-to-left language mirrors the component.
        Assert.DoesNotMatch(@"\b(margin|padding|border)-(left|right)\b|\b(left|right)\s*:|text-align:\s*(left|right)|\bfloat\b", css);
        Assert.Contains("padding-inline-start", css);
        Assert.Contains("inset-inline-end", css);
        // No width is fixed in pixels: the component takes the width of the column, from a small phone to a desktop.
        Assert.DoesNotMatch(@"\bwidth:\s*[\d.]+px", css);
    }

    [Fact]
    public async Task The_pay_step_opens_with_one_line_that_says_what_is_paid_on_which_network_and_offers_the_way_back()
    {
        var view = await RenderAsync();

        // The step the payer has done is one calm line, not a box: what is paid, on which network, and "Change" beside it.
        var order = ClassesInOrder(view.Pay);
        Assert.True(First(order, "exchangepay-summary") < First(order, "exchangepay-memo-missing"));
        Assert.True(First(order, "exchangepay-summary") < First(order, "exchangepay-field"));
        var summary = view.Pay.Part(".exchangepay-summary");
        Assert.DoesNotContain("alert", summary.Attribute("class")!);
        Assert.False(summary.Has(".alert"));
        Assert.Null(summary.Attribute("v-if"));
        Assert.Equal("{{ tx('summary', [assetLabel, isolated(selected.networkName)]) }}", summary.TextOf("h6#ExchangePayPayTitle"));
        Assert.Equal("{0} on {1}", view.Strings.Value<string>("summary"));

        // The one button that brings the list back stands in that line. It says "Change" to the eye and
        // "Change network" to who hears it alone, and a finger can hit it.
        var change = view.Pay.Parts("button").Single(button => button.Attribute("v-on:click") == "choose");
        Assert.Equal(1, summary.Count("button"));
        Assert.Equal("choose", summary.Attribute("button", "v-on:click"));
        Assert.Equal(("button", "tx('change_network')", "{{ tx('change') }}"), (change.Attribute("type"), change.Attribute(":aria-label"), change.Text));
        Assert.Contains("exchangepay-change", change.Attribute("class")!.Split(' '));
        Assert.Equal(("Change", "Change network"), (view.Strings.Value<string>("change"), view.Strings.Value<string>("change_network")));
        var changeStyle = Declarations(view.Style, ".exchangepay-pay .exchangepay-change");
        Assert.Equal(("2.75rem", "2.75rem", "0 0 auto"), (changeStyle["min-width"], changeStyle["min-height"], changeStyle["flex"]));

        // A long name takes a second line and pushes the button under it instead of out of the box.
        Assert.Equal("wrap", Declarations(view.Style, ".exchangepay-pay .exchangepay-summary")["flex-wrap"]);
        var text = Declarations(view.Style, ".exchangepay-pay .exchangepay-summary-text");
        Assert.Equal(("0", "anywhere"), (text["min-width"], text["overflow-wrap"]));
    }

    [Fact]
    public async Task The_amount_is_copied_like_the_address_whenever_the_invoice_names_one()
    {
        var view = await RenderAsync();

        // A wallet's send form asks for the address, the network and the amount. The amount has its row with its
        // copy button in every mode that names an amount; only an invoice of any amount has none.
        var rows = view.Pay.Parts(".exchangepay-field");
        Assert.Equal(["ExchangePayAmount", "ExchangePayAddress", "ExchangePayMemo"], rows.Select(row => row.Attribute(".form-floating", "id")!));
        Assert.Equal("!anyAmount", rows[0].Attribute("v-if"));
        Assert.Matches(@"anyAmount \(\) \{[^}]*return !!this\.selected && !this\.selected\.exactAmount && !!this\.model\.isUnsetTopUp;\s*\}", view.Script);
        Assert.Equal("{{ copiedWhat === 'amount' ? tx('copied_amount') : tx('amount', [info.asset]) }}", rows[0].TextOf("label"));
        Assert.Equal("Amount ({0})", view.Strings.Value<string>("amount"));
        // The amount stands first: before the QR code, which holds the address alone.
        var order = ClassesInOrder(view.Pay);
        Assert.True(First(order, "exchangepay-field") < First(order, "qr-container"));

        // In its place an invoice of any amount says so, with the least that the network credits said openly.
        var any = view.Pay.Part(".exchangepay-field + .exchangepay-note");
        Assert.NotNull(any.Attribute("v-else"));
        Assert.Equal("{{ tx('any_amount_body', [info.asset]) }} {{ tx('min_deposit_note', [selected.minDeposit, info.asset]) }}", any.Text);
        Assert.Equal("selected.minDeposit", any.Attribute("span", "v-if"));
        Assert.Equal("Send any amount of {0} to this address.", view.Strings.Value<string>("any_amount_body"));
        Assert.Equal("Transfers below {0} {1} are not credited on this network.", view.Strings.Value<string>("min_deposit_note"));

        // That the amount has to arrive to the last digit is said at the amount, in a sentence and not in a box.
        var exact = view.Pay.Part(".exchangepay-exact");
        Assert.Equal(("selected.exactAmount", "{{ tx('exact_note') }}"), (exact.Attribute("v-if"), exact.Text));
        Assert.DoesNotContain("alert", exact.Attribute("class")!);
        Assert.True(First(order, "exchangepay-field") < First(order, "exchangepay-exact"));
        Assert.True(First(order, "exchangepay-exact") < First(order, "qr-container"));
        Assert.Equal("Exactly this amount must arrive, to the last digit. Add any sending fee on top.", view.Strings.Value<string>("exact_note"));
    }

    [Fact]
    public async Task Only_the_warning_about_the_memo_is_a_coloured_box_and_nothing_the_payer_reads_is_small_or_grey()
    {
        var view = await RenderAsync();

        // A box in a colour says "read this first". With three of them none is read: the pay step keeps one,
        // for the mistake that loses money, and the error that stands in its place when the memo is missing.
        Assert.Equal(["exchangepay-memo-missing", "exchangepay-memo-warning"],
            view.Pay.Parts(".alert").Select(box => box.Attribute("class")!.Split(' ').First(c => c.StartsWith("exchangepay-", StringComparison.Ordinal))));
        Assert.All(view.Pay.Parts(".alert"), box => Assert.Contains("alert-danger", box.Attribute("class")!.Split(' ')));
        Assert.Equal(2, view.Pay.Count("[role=alert]"));
        Assert.All(view.Pay.Parts("[role=alert]"), box => Assert.Contains("alert", box.Attribute("class")!.Split(' ')));

        // Everything else is said in the size and the colour of the page's text.
        Assert.False(view.Pay.Has("small, .small, .text-muted, .text-secondary, .alert-info, .alert-warning, .fs-6, .opacity-50, .opacity-75"));
        var rules = Rules(view.Style).Where(rule => rule.Selectors.Any(selector => selector.StartsWith(".exchangepay-pay ", StringComparison.Ordinal))).ToList();
        Assert.All(rules, rule => Assert.False(rule.Declarations.ContainsKey("font-size") || rule.Declarations.ContainsKey("opacity")));
        foreach (var said in new[] { "note", "caption", "only", "more-title", "more-text", "whole" })
        {
            Assert.True(view.Pay.Has($".exchangepay-{said}"), said);
            Assert.Equal("var(--btcpay-body-text)", Declarations(view.Style, $".exchangepay-pay .exchangepay-{said}")["color"]);
        }
        // So is the hint under the list of networks.
        var hint = view.Picker.Part(".exchangepay-hint");
        Assert.Equal("{{ tx('pick_hint') }}", hint.Text);
        Assert.DoesNotContain(hint.Attribute("class")!.Split(' '), c => c is "small" or "text-muted");
        Assert.Equal("var(--btcpay-body-text)", Declarations(view.Style, ".exchangepay-networks .exchangepay-hint")["color"]);
    }

    [Fact]
    public async Task Every_copy_button_has_a_name_and_the_size_of_a_finger_and_a_press_on_its_row_copies_too()
    {
        var view = await RenderAsync();

        var rows = view.Pay.Parts(".exchangepay-field");
        Assert.Equal(3, rows.Count);
        foreach (var (row, id, text, what) in new[] { (rows[0], "ExchangePayAmount", "plainDue", "amount"), (rows[1], "ExchangePayAddress", "selected.address", "address"), (rows[2], "ExchangePayMemo", "selected.memo", "memo") })
        {
            // The row is the large thing to hit: a press anywhere on it copies what its button copies, and the
            // button says so, as it does for a press on the QR code.
            Assert.Contains("input-group", row.Attribute("class")!.Split(' '));
            Assert.Contains("clipboard-button", row.Attribute("class")!.Split(' '));
            Assert.Equal(text, row.Attribute(":data-clipboard"));
            Assert.Equal($"#{id} [data-clipboard]", row.Attribute("data-clipboard-confirm-element"));
            Assert.All(view.Pay.Parts(row.Attribute("data-clipboard-confirm-element")!.Replace("[data-clipboard]", "button.clipboard-button")),
                button => Assert.Equal(text, button.Attribute(":data-clipboard")));
            Assert.Equal($"copied('{what}', $event)", row.Attribute("v-on:click"));
            // It is no second button: the button inside it is the stop of the Tab key and what a screen reader finds.
            Assert.Null(row.Attribute("role"));
            Assert.Null(row.Attribute("tabindex"));
            // BTCPay Server's component draws its button as an icon without a name. The row names it.
            Assert.Equal(id, row.Attribute("[v-copy-name]", "id"));
            Assert.Equal($"tx('copy_{what}')", row.Attribute("[v-copy-name]", "v-copy-name"));
            Assert.All(row.Parts("button"), button => Assert.Null(button.Attribute("aria-label")));
        }
        Assert.Equal(("Copy amount", "Copy address", "Copy memo or tag"),
            (view.Strings.Value<string>("copy_amount"), view.Strings.Value<string>("copy_address"), view.Strings.Value<string>("copy_memo")));
        // The name is put on when the row comes into the page and whenever the page is drawn again, which can
        // swap one form of the address for the other.
        Assert.Matches(@"const nameCopyButtons = \(row, binding\) => row\.querySelectorAll\('button\[data-clipboard\]'\)\.forEach\(button => \{\s*button\.setAttribute\('aria-label', binding\.value\);\s*button\.setAttribute\('title', binding\.value\);\s*\}\);",
            view.Script);
        Assert.Contains("directives: { copyName: { inserted: nameCopyButtons, componentUpdated: nameCopyButtons } },", view.Script);

        // A finger needs 44px. The button has them, at the end of its row, with an icon in a size of its own.
        var button = Declarations(view.Style, ".exchangepay-pay .exchangepay-field .clipboard-button");
        Assert.Equal(("2.75rem", "2.75rem", "0 0 auto", "auto"), (button["min-width"], button["min-height"], button["flex"], button["margin-inline-start"]));
        Assert.Equal("1.25rem", Declarations(view.Style, ".exchangepay-pay .exchangepay-field .clipboard-button .icon")["--icon-size"]);
    }

    [Fact]
    public async Task What_was_copied_is_said_once_BTCPay_Server_s_script_has_copied_it_and_not_before()
    {
        var view = await RenderAsync();

        // Who does not see the check mark hears what was copied. The element is on the page before its words:
        // a screen reader says only what changes in an element it already knows.
        var said = view.Pay.Part(".exchangepay-copied");
        Assert.Equal((null, "status", "polite", "{{ copiedNote }}"), (said.Attribute("v-if"), said.Attribute("role"), said.Attribute("aria-live"), said.Text));
        Assert.Contains("visually-hidden", said.Attribute("class")!.Split(' '));
        Assert.False(view.Pay.Has("[data-group] .exchangepay-copied"));
        Assert.Matches(@"copiedNote \(\) \{\s*return this\.copiedWhat \? this\.tx\('copied_' \+ this\.copiedWhat\) : '';\s*\}", view.Script);
        // The label of the row says it to the eye, for as long as the check mark is shown.
        foreach (var (id, what, label) in new[] { ("ExchangePayAmount", "amount", "tx('amount', [info.asset])"), ("ExchangePayAddress", "address", "tx('address')"), ("ExchangePayMemo", "memo", "tx('memo')") })
            Assert.Equal($"{{{{ copiedWhat === '{what}' ? tx('copied_{what}') : {label} }}}}", view.Pay.TextOf($"#{id} label"));
        Assert.Equal(("Amount copied", "Address copied", "Memo or tag copied"),
            (view.Strings.Value<string>("copied_amount"), view.Strings.Value<string>("copied_address"), view.Strings.Value<string>("copied_memo")));
        Assert.Equal(("Address", "Memo / tag"), (view.Strings.Value<string>("address"), view.Strings.Value<string>("memo")));
        Assert.Matches(@"data \(\) \{\s*return \{[^}]*\bcopiedWhat: null\b", view.Script);
        Assert.Contains("const copiedFor = 2500;", view.Script);
        Assert.Matches(@"say \(what\) \{\s*this\.copiedWhat = what;\s*clearTimeout\(this\.copiedTimer\);\s*this\.copiedTimer = setTimeout\(\(\) => \{ this\.copiedWhat = null; \}, copiedFor\);\s*\}", view.Script);

        // A browser can refuse the clipboard to a page. The component copies nothing itself; it waits for the
        // mark BTCPay Server's script sets once the text is on the clipboard, and gives up when none comes.
        Assert.DoesNotContain("navigator.clipboard", view.Script);
        Assert.DoesNotContain("execCommand", view.Script);
        Assert.Matches(@"copied \(what, event\) \{[\s\S]*?const pressed = event\.target\.closest\('\[data-clipboard\]'\);\s*if \(!pressed\) return;\s*const elsewhere = pressed\.dataset\.clipboardConfirmElement;\s*const marked = elsewhere && this\.\$el\.querySelector\(elsewhere\) \|\| pressed;",
            view.Script);
        Assert.Matches(@"const look = \(\) => \{\s*if \(marked\.dataset\.clipboardConfirming\) \{\s*this\.say\(what\);[\s\S]*?\} else if \(\+\+looks < copyLooks\) setTimeout\(look, copyLookEvery\);\s*\};", view.Script);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(view.Script, @"this\.say\(").Count);
        // That script takes the focus off what was pressed. After a press from the keyboard the button gets it
        // back, so the next Tab goes on from there and not from the top of the page.
        Assert.Contains("const byKeyboard = event.detail === 0;", view.Script);
        Assert.Contains("if (byKeyboard && this.$el.contains(pressed)) pressed.focus({ preventScroll: true });", view.Script);
    }

    [Fact]
    public async Task The_QR_code_says_under_itself_that_it_holds_the_address_alone()
    {
        var view = await RenderAsync();

        // A payer who scans expects the amount to come with the address. It does not: the code holds the address.
        var caption = view.Pay.Part(".qr-container + .exchangepay-caption");
        Assert.Equal("{{ tx('qr_caption') }}", caption.Text);
        Assert.Equal("Scan the code, or tap it to copy the address. Enter the amount yourself.", view.Strings.Value<string>("qr_caption"));
        Assert.Equal("center", Declarations(view.Style, ".exchangepay-pay .exchangepay-caption")["text-align"]);
        // The tap that copies says so in the label of the address, like a press on the address' own row.
        Assert.Equal("copied('address', $event)", view.Pay.Attribute(".qr-container", "v-on:click"));
    }

    [Fact]
    public async Task The_whole_address_can_be_read_inside_the_page_in_groups_of_four()
    {
        var view = await RenderAsync();

        // The row shows the start and the end of a long address. Who compares all of it with what the wallet
        // shows opens it under the row: in the page, where a phone has no pointer to hover with and no room for a pop-up.
        var whole = view.Pay.Part(".exchangepay-field + details.exchangepay-full");
        Assert.Null(whole.Attribute("open"));
        Assert.Equal("{{ tx('full_address') }}", whole.TextOf("summary"));
        Assert.Equal("Show full address", view.Strings.Value<string>("full_address"));
        Assert.False(whole.Has("[data-bs-toggle], [data-bs-target], [title]"));
        // Four characters are compared at a glance. An address reads from left to right in every language and is no word to translate.
        var address = whole.Part("p.exchangepay-whole");
        Assert.Equal(("ltr", "no"), (address.Attribute("dir"), address.Attribute("translate")));
        var group = address.Part("span");
        Assert.Equal(("(group, index) in addressGroups", "index", "{{ group }}"), (group.Attribute("v-for"), group.Attribute(":key"), group.Text));
        Assert.Contains("exchangepay-group", group.Attribute("class")!.Split(' '));
        Assert.Matches(@"addressGroups \(\) \{[^}]*return this\.selected && this\.selected\.address \? this\.selected\.address\.match\(/\.\{1,4\}/gu\) : \[\];\s*\}", view.Script);
        // The groups stay whole and take as many lines as they need, in the theme's fixed-width letters.
        var style = Declarations(view.Style, ".exchangepay-pay .exchangepay-whole");
        Assert.Equal(("anywhere", "var(--btcpay-font-monospace)"), (style["overflow-wrap"], style["font-family"]));
        Assert.Equal("inline-block", Declarations(view.Style, ".exchangepay-pay .exchangepay-group")["display"]);
        // What opens it is as high as a finger needs and shows where the focus is.
        Assert.Contains("exchangepay-more-title", whole.Attribute("summary", "class")!.Split(' '));
        Assert.Equal("2.75rem", Declarations(view.Style, ".exchangepay-pay .exchangepay-more-title")["min-height"]);
        Assert.True(Declarations(view.Style, ".exchangepay-pay .exchangepay-more-title:focus-visible").ContainsKey("outline"));
    }

    [Fact]
    public async Task Why_the_amount_is_exact_or_may_come_in_parts_waits_under_Details()
    {
        var view = await RenderAsync();

        // What every payer has to do stands on the page; why, and what else is allowed, is one press away.
        var details = view.Pay.Part("details.exchangepay-details");
        Assert.Equal(("!anyAmount", null), (details.Attribute("v-if"), details.Attribute("open")));
        Assert.Equal("{{ tx('details') }}", details.TextOf("summary"));
        Assert.Contains("exchangepay-more-title", details.Attribute("summary", "class")!.Split(' '));
        var texts = details.Parts("p");
        Assert.Equal(2, texts.Count);
        Assert.Equal((null, "{{ tx(selected.exactAmount ? 'exact_body' : 'partial_body') }}"), (texts[0].Attribute("v-if"), texts[0].Text));
        Assert.Equal(("selected.minDeposit", "{{ tx('min_deposit_note', [selected.minDeposit, info.asset]) }}"), (texts[1].Attribute("v-if"), texts[1].Text));
        Assert.Equal("Details", view.Strings.Value<string>("details"));
        Assert.Equal("You can also pay in more than one transfer: every transfer to this address is counted until the invoice expires.", view.Strings.Value<string>("partial_body"));
        Assert.StartsWith("The payment is recognised by its exact amount, to the last digit.", view.Strings.Value<string>("exact_body"));
        // It is the last thing of the step.
        var order = ClassesInOrder(view.Pay);
        Assert.Equal(order.Count - 1, order.FindLastIndex(c => c.Split(' ').Contains("exchangepay-more-text")));
    }

    [Fact]
    public async Task The_payer_is_told_to_send_on_this_network_alone_and_that_the_page_updates_by_itself()
    {
        var view = await RenderAsync();

        // A sentence with a sign beside it, not a second box: the network stands in the heading already.
        var only = view.Pay.Part("p.exchangepay-only");
        Assert.DoesNotContain("alert", only.Attribute("class")!);
        Assert.Equal("{{ tx('network_only', [info.asset, isolated(selected.networkName)]) }}", only.TextOf(".exchangepay-only-text"));
        Assert.Equal("true", only.Attribute(".exchangepay-only-icon", "aria-hidden"));
        Assert.True(only.Has(".exchangepay-only-icon svg.icon-warning"));
        Assert.Equal("Send only {0} on {1}. Other assets or networks can be lost.", view.Strings.Value<string>("network_only"));

        // The payment is found in the exchange account's list of deposits, minutes after the payer pressed
        // "send". A page that stays as it is does not mean that nothing came.
        var after = view.Pay.Part("p.exchangepay-after");
        Assert.Equal("{{ tx('after_sending') }}", after.Text);
        Assert.Equal("After you send, this page updates by itself. This can take a few minutes.", view.Strings.Value<string>("after_sending"));

        // Both come after everything that is copied, and before the details.
        var order = ClassesInOrder(view.Pay);
        Assert.True(First(order, "exchangepay-memo") < First(order, "exchangepay-only"));
        Assert.True(First(order, "exchangepay-only") < First(order, "exchangepay-after"));
        Assert.True(First(order, "exchangepay-after") < First(order, "exchangepay-details"));
    }

    [Fact]
    public async Task The_focus_goes_to_the_heading_of_the_step_that_comes_up()
    {
        var view = await RenderAsync();

        // When a step goes, what had the focus goes with it, and a keyboard or a screen reader would be put
        // back at the top of the page. Each step has a heading that can take the focus without being a stop of the Tab key.
        foreach (var heading in new[] { view.Picker.Part("h6#ExchangePayNetworksTitle"), view.Pay.Part("h6#ExchangePayPayTitle"), view.Card.Part("h6#ExchangePayCardTitle") })
            Assert.Equal(("title", "-1"), (heading.Attribute("ref"), heading.Attribute("tabindex")));
        // One heading at a time is on the page: each stands in a step of its own, and the steps exclude each other.
        Assert.Equal(3, view.Template.Count("[ref=title]"));
        Assert.Equal(("picking && !carding", "!carding"), (view.Picker.Attribute("v-if"), view.Pay.Attribute("v-else-if")));
        Assert.Equal(("!carding", null), (view.Card.Attribute(".exchangepay-card-open", "v-if"), view.Card.Part("h6").Attribute("v-if")));
        Assert.NotNull(view.Template.Part(".exchangepay-card > [data-group]").Attribute("v-else"));
        Assert.True(view.Template.Has(".exchangepay-card > [data-group] > h6#ExchangePayCardTitle"));
        // It is given once the new step is on the page.
        Assert.Matches(@"focusStep \(\) \{[^}]*this\.\$nextTick\(\(\) => \{ if \(this\.\$refs\.title\) this\.\$refs\.title\.focus\(\); \}\);\s*\}", view.Script);
        // By what the payer does: asking for the list, keeping the network, and a pick that went through.
        Assert.Matches(@"choose \(\) \{[^}]*this\.choosing = true;\s*this\.focusStep\(\);\s*\}", view.Script);
        Assert.Matches(@"keep \(\) \{\s*this\.choosing = false;\s*this\.focusStep\(\);\s*\}", view.Script);
        Assert.Matches(@"arrived \(\) \{\s*this\.choosing = false;\s*this\.withdrawn = false;\s*this\.error = null;\s*this\.failed = null;\s*this\.focusStep\(\);\s*\}", view.Script);
        // And by opening and leaving the step for a gift card, and by each thing that step shows in turn.
        Assert.Matches(@"openCard \(\) \{[^}]*this\.cardOpen = true;\s*this\.focusStep\(\);\s*\}", view.Script);
        Assert.Matches(@"closeCard \(\) \{[^}]*this\.cardOpen = false;\s*this\.focusStep\(\);\s*\}", view.Script);
        Assert.Matches(@"cardShow \(stage\) \{[^}]*this\.cardStage = stage;\s*this\.focusStep\(\);\s*\}", view.Script);
        Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(view.Script, @"this\.focusStep\(\);").Count);
        // Never by the page alone: a page that opens does not pull the focus, or a phone's keyboard, to the component.
        Assert.DoesNotContain("autofocus", view.Template.Html);
        Assert.DoesNotMatch(@"\b(created|mounted|activated) \(\)", view.Script);
    }

    [Fact]
    public async Task A_pick_that_gets_no_answer_is_given_up_and_can_be_tried_again_with_one_press()
    {
        var view = await RenderAsync();

        // A call without an end would leave every row of the list switched off, with no way on.
        Assert.Contains("const reserveLimit = 30000;", view.Script);
        Assert.Matches(@"const limit = new AbortController\(\);\s*const timer = setTimeout\(\(\) => limit\.abort\(\), reserveLimit\);", view.Script);
        Assert.Matches(@"body: JSON\.stringify\(\{ network: networkId \}\),\s*signal: limit\.signal\s*\}\);", view.Script);
        // What the payer reads then says what happened, and the list is back in use whatever happened.
        Assert.Contains("this.fail(networkId, this.tx(limit.signal.aborted ? 'select_slow' : 'select_failed'));", view.Script);
        Assert.Matches(@"\} finally \{\s*clearTimeout\(timer\);\s*this\.busy = false;\s*this\.pending = null;\s*\}", view.Script);
        Assert.Matches(@"fail \(networkId, text\) \{\s*this\.failed = networkId;\s*this\.error = text;\s*\}", view.Script);
        Assert.Equal("Preparing the address took too long. Please try again.", view.Strings.Value<string>("select_slow"));
        Assert.Equal("The network could not be selected. Please try again.", view.Strings.Value<string>("select_failed"));

        // The error is an alert, and the way on stands right under it: the same network again with one press.
        var error = view.Picker.Part(".exchangepay-error");
        Assert.Equal(("error", "alert", "{{ error }}"), (error.Attribute("v-if"), error.Attribute("role"), error.Text));
        var retry = view.Picker.Part(".exchangepay-error + button.exchangepay-retry");
        Assert.Equal(("button", "error && failed", "busy", "pick(failed)", "{{ tx('try_again') }}"),
            (retry.Attribute("type"), retry.Attribute("v-if"), retry.Attribute(":disabled"), retry.Attribute("v-on:click"), retry.Text));
        Assert.Equal("Try again", view.Strings.Value<string>("try_again"));
        Assert.Equal("2.75rem", Declarations(view.Style, ".exchangepay-networks .exchangepay-retry")["min-height"]);
        // The list stays as it was, with what was typed into the search: nothing of a failure empties it.
        Assert.DoesNotMatch(@"fail \(networkId, text\) \{[^}]*query", view.Script);
        // A new try, and the list asked for again, start without the old error.
        Assert.Matches(@"this\.busy = true;\s*this\.pending = networkId;\s*this\.error = null;\s*this\.failed = null;", view.Script);
    }

    [Fact]
    public async Task While_an_address_is_prepared_the_pressed_row_shows_it_and_who_does_not_see_it_hears_it()
    {
        var view = await RenderAsync();

        // The payer looks at the row that was pressed. The sign stands there, in the place of the mark of the network in use.
        var busy = view.Picker.Part(".exchangepay-list > button .exchangepay-network-check + .exchangepay-network-busy");
        Assert.Equal(("pending === n.id", "true"), (busy.Attribute("v-else-if"), busy.Attribute("aria-hidden")));
        Assert.True(busy.Has(".spinner-border.spinner-border-sm"));
        Assert.Matches(@"data \(\) \{\s*return \{[^}]*\bpending: null\b", view.Script);
        Assert.Equal("0 0 auto", Declarations(view.Style, ".exchangepay-networks .exchangepay-network-busy")["flex"]);

        // The words are said in an element that is on the page from the start and holds nothing until then.
        var status = view.Picker.Part(".exchangepay-status");
        Assert.Equal((null, "status", "polite", "{{ busy ? tx('preparing') : '' }}"),
            (status.Attribute("v-if"), status.Attribute("role"), status.Attribute("aria-live"), status.Text));
        Assert.Contains("visually-hidden", status.Attribute("class")!.Split(' '));
        Assert.Equal("Preparing the address …", view.Strings.Value<string>("preparing"));
        // Nothing else of the picker says "preparing": it is said once.
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(view.Template.Html, @"tx\('preparing'\)").Count);
    }

    [Fact]
    public async Task A_page_that_missed_the_news_of_a_pick_does_not_show_the_old_address_as_the_new_one()
    {
        var view = await RenderAsync();

        // The server has the new network. BTCPay Server's page asks for the invoice again and, when that call
        // fails, keeps what it had without a word. The step that shows where to pay comes up only when the
        // page holds the network that was picked; until then the payer stays on the list and is told.
        Assert.Matches(@"await this\.\$root\.fetchData\(\);\s*\}\s*if \(paymentMethodId !== this\.model\.paymentMethodId\) return;[^}]*if \(this\.current\(\{ id: networkId \}\)\) this\.arrived\(\);\s*else this\.fail\(networkId, this\.tx\('select_stale'\)\);",
            view.Script);
        Assert.Equal("The network is selected, but this page could not be updated. Please try again.", view.Strings.Value<string>("select_stale"));
        // When the news arrives by itself after all, the step comes up without another press.
        Assert.Matches(@"\} else if \(this\.failed && this\.current\(\{ id: this\.failed \}\)\) \{[^}]*this\.arrived\(\);\s*\}", view.Script);
        // "Try again" asks the server for the same network, which answers a network it already holds with its address.
        Assert.Equal("pick(failed)", view.Picker.Attribute(".exchangepay-retry", "v-on:click"));
    }

    [Fact]
    public async Task The_asset_is_called_what_the_store_calls_it_with_the_code_a_wallet_lists_it_under()
    {
        var view = await RenderAsync();

        // The server sends the store's name for the asset next to its code. The question and the heading say
        // both, "Dollar Tether (USDT)"; a name that is the code again is said once.
        Assert.Matches(@"assetLabel \(\) \{[^}]*const code = this\.info\.asset, name = \(this\.info\.assetName \|\| ''\)\.trim\(\);\s*return name && plain\(name\) !== plain\(code\) \? this\.tx\('asset_named', \[name, code\]\) : code;\s*\}",
            view.Script);
        Assert.Equal("{0} ({1})", view.Strings.Value<string>("asset_named"));
        Assert.Contains("[assetLabel]", view.Picker.TextOf("#ExchangePayNetworksTitle"));
        Assert.Contains("[assetLabel,", view.Pay.TextOf("#ExchangePayPayTitle"));
        // What is typed into a wallet stays the code alone: the label of the amount and the sentence about the network.
        Assert.Contains("tx('amount', [info.asset])", view.Pay.TextOf("#ExchangePayAmount label"));
        Assert.Contains("tx('network_only', [info.asset,", view.Pay.TextOf(".exchangepay-only-text"));
    }

    [Fact]
    public async Task A_payment_method_without_a_network_says_so_in_the_place_of_the_question()
    {
        var view = await RenderAsync();

        // A question with no answer to pick would say nothing, and the hint under it would point at an empty list.
        var none = view.Picker.Part("#ExchangePayNetworksTitle + .exchangepay-none");
        Assert.Equal("networks.length", view.Picker.Attribute("#ExchangePayNetworksTitle", "v-if"));
        Assert.NotNull(none.Attribute("v-else"));
        Assert.Equal(("alert", "{{ tx('no_networks') }}"), (none.Attribute("role"), none.Text));
        Assert.Equal("networks.length", view.Picker.Attribute(".exchangepay-hint", "v-if"));
        Assert.Equal("No network is available for this payment right now. Please use another payment method or contact the store.",
            view.Strings.Value<string>("no_networks"));
    }

    [Fact]
    public async Task No_icon_of_the_pay_step_takes_the_size_the_payment_box_sets_for_its_own_icons()
    {
        var view = await RenderAsync();

        // The payment box sets its icons to 64px, for the mark in the QR code. The pay step draws the copy icon
        // of each row (the address has two forms) and the sign beside the sentence about the network.
        var sized = Rules(view.Style).Where(rule => rule.Declarations.ContainsKey("--icon-size")).SelectMany(rule => rule.Selectors).ToList();
        Assert.Equal(5, view.Pay.Count("svg.icon"));
        Assert.Equal(4, view.Pay.Count(".exchangepay-field .clipboard-button svg.icon"));
        Assert.Equal(1, view.Pay.Count(".exchangepay-only-icon svg.icon"));
        Assert.Contains(".exchangepay-pay .exchangepay-field .clipboard-button .icon", sized);
        Assert.Contains(".exchangepay-pay .exchangepay-only-icon .icon", sized);
    }

    [Fact]
    public async Task One_layout_serves_a_phone_a_tablet_and_a_desktop_and_holds_from_the_narrowest_payment_box_to_the_widest()
    {
        var view = await RenderAsync();

        // BTCPay Server's payment box is as wide as its QR code at the least and has one greatest width, on every
        // screen: the component is never given more or less. Read from BTCPay Server's own style sheet, so a
        // version that changes the box is noticed here.
        var site = RepositoryFiles.Read("submodules", "btcpayserver", "BTCPayServer", "wwwroot", "main", "site.css");
        var box = Declarations(site, ".payment-box");
        Assert.Equal(("256px", "var(--qr-size)", "320px"), (box["--qr-size"], box["min-width"], box["max-width"]));
        // So nothing asks for the width of the screen: there is no rule for one kind of device and none for another.
        Assert.DoesNotContain("@", view.Style);
        var pay = Rules(view.Style).Where(rule => rule.Selectors.Any(selector => selector.StartsWith(".exchangepay-pay ", StringComparison.Ordinal))).ToList();
        Assert.True(pay.Count >= 15);
        var declared = pay.SelectMany(rule => rule.Declarations).ToList();
        Assert.DoesNotContain(declared, d => System.Text.RegularExpressions.Regex.IsMatch(d.Value, @"\d(vw|vh|vmin|vmax)\b"));
        Assert.DoesNotContain(declared, d => d.Key == "position" || d.Key == "white-space" || d.Key == "overflow-x");

        // Nothing of the pay step asks for more room than a finger's 44px: every least or fixed size is at most that.
        const decimal rem = 16m, finger = 2.75m;
        foreach (var size in declared.Where(d => d.Key is "width" or "min-width" or "flex-basis" or "height" or "min-height"))
        {
            var value = System.Text.RegularExpressions.Regex.Match(size.Value, @"^([\d.]+)rem$|^0$");
            Assert.True(value.Success, $"{size.Key}: {size.Value}");
            Assert.True(size.Value == "0" || decimal.Parse(value.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) <= finger, $"{size.Key}: {size.Value}");
        }

        // The row of the address at each width of the box. BTCPay Server's component puts 8px between the text
        // and its button and starts the text 3px in; the button takes 44px. What is left has to hold the last
        // 15 characters of the address, which the component keeps whole, in the page's 14px text.
        Assert.Equal("var(--btcpay-space-s)", Declarations(site, ".truncate-center")["gap"]);
        Assert.Equal("3px", Declarations(site, ".payment-box .input-group .form-control-plaintext")["padding-left"]);
        const decimal gap = 8m, inset = 3m, letter = 14m * 0.65m, kept = 15m;
        var text = Declarations(view.Style, ".exchangepay-pay .exchangepay-field .truncate-center .truncate-center-truncated");
        var left = System.Text.RegularExpressions.Regex.Match(text["max-width"], @"^calc\(100% - ([\d.]+)rem\)$");
        Assert.True(left.Success, text["max-width"]);
        var reserved = decimal.Parse(left.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * rem;
        // The room the text leaves is the button's and the gap's, to the pixel: the two never overlap.
        Assert.Equal(finger * rem + gap, reserved);
        Assert.Equal(("0 1 auto", "0"), (text["flex"], text["min-width"]));
        foreach (var width in new[] { 256m, 288m, 320m })
            Assert.True(width - inset - reserved >= kept * letter, $"At {width}px the address has {width - inset - reserved}px.");
        // The start of the address gives way and ends in an ellipsis; the end stays.
        var start = Declarations(view.Style, ".exchangepay-pay .exchangepay-field .truncate-center .truncate-center-start");
        Assert.Equal(("0", "hidden", "ellipsis"), (start["min-width"], start["overflow"], start["text-overflow"]));

        // Whatever is a sentence takes another line instead of leaving the box, in any language's longest word.
        foreach (var sentence in new[] { "note", "caption", "only", "more-text" })
            Assert.Equal("break-word", Declarations(view.Style, $".exchangepay-pay .exchangepay-{sentence}")["overflow-wrap"]);
        Assert.Equal("0", Declarations(view.Style, ".exchangepay-pay .exchangepay-only-text")["min-width"]);
    }

    [Fact]
    public async Task A_name_inside_a_sentence_keeps_its_brackets_in_a_text_that_runs_from_right_to_left()
    {
        var view = await RenderAsync();

        // "Tron (TRC20)" inside an Arabic or Hebrew sentence would have its closing bracket moved to the other
        // end. In the list a <bdi> keeps the name apart; inside a text the marks that do the same are put around it.
        Assert.Contains(@"const isolate = text => '\u2068' + (text == null ? '' : String(text)) + '\u2069';", view.Script);
        Assert.Matches(@"isolated \(name\) \{\s*return isolate\(name\);\s*\}", view.Script);
        // Every sentence that takes the network's name takes it that way.
        var uses = System.Text.RegularExpressions.Regex.Matches(view.Template.Html, @"tx\('([a-z_]+)', \[[^\]]*selected\.networkName[^\]]*\]\)");
        Assert.Equal(["keep_network", "network_only", "summary"], uses.Select(use => use.Groups[1].Value).Order());
        Assert.All(uses, use => Assert.Contains("isolated(selected.networkName)", use.Value));
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(view.Template.Html, @"selected\.networkName").Count);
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
