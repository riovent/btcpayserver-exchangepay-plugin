using System.Text.RegularExpressions;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The step of the checkout component that takes a gift card: where it stands, what it asks for, what it
/// sends and where, and what it says before and after a card is redeemed. As with the other steps, the
/// template and the script the browser is given are read here; a browser is not run.
/// </summary>
public sealed partial class CheckoutViewTests
{
    /// <summary>The step behind the button, and what it shows in turn: the fields, the question, the outcome.</summary>
    private static (RenderedView Open, RenderedView Form, RenderedView Confirm, RenderedView Done) CardStep(CheckoutView view)
    {
        var open = view.Template.Part(".exchangepay-card > [data-group]");
        var shown = open.Parts(".exchangepay-card > [data-group] > [data-group]");
        Assert.Equal(3, shown.Count);
        Assert.Equal(("cardStage === 'form'", "cardStage === 'confirm'"), (shown[0].Attribute("v-if"), shown[1].Attribute("v-else-if")));
        Assert.NotNull(shown[2].Attribute("v-else"));
        return (open, shown[0], shown[1], shown[2]);
    }

    /// <summary>The body of a method of the component, from its name to the brace that ends it.</summary>
    private static string Method(CheckoutView view, string signature)
    {
        var from = view.Script.IndexOf($"                {signature} {{\n", StringComparison.Ordinal);
        Assert.True(from >= 0, $"The component has no \"{signature}\".");
        const string end = "\n                }";
        return view.Script[from..(view.Script.IndexOf(end, from, StringComparison.Ordinal) + end.Length)];
    }

    [Fact]
    public async Task A_gift_card_is_one_button_under_the_steps_until_the_payer_asks_for_it_and_then_stands_in_their_place()
    {
        var view = await RenderAsync();

        // The whole of it is there only where the store takes a gift card, and comes after the two steps.
        Assert.Equal("cards.length", view.Card.Attribute("v-if"));
        Assert.Equal(["exchangepay-networks", "exchangepay-pay", "exchangepay-card"],
            view.Template.Parts(".exchangepay > *").Select(step => step.Attribute("class")!.Split(' ').First(c => c.StartsWith("exchangepay-", StringComparison.Ordinal))));
        Assert.Contains("return (this.info.giftCards && this.info.giftCards.kinds) || [];", view.Script);
        Assert.Matches(@"carding \(\) \{\s*return this\.cardOpen && this\.cards\.length > 0;\s*\}", view.Script);
        Assert.Contains("cardOpen: false,", view.Script);

        // Closed, it is a button and no more: the way to pay that most payers came for is not pushed down the page.
        var button = view.Card.Part(".exchangepay-card > button");
        Assert.Equal(("button", "!carding", "openCard", "{{ tx('card_open') }}"), (button.Attribute("type"), button.Attribute("v-if"), button.Attribute("v-on:click"), button.Text));
        Assert.Contains("btn-link", button.Attribute("class")!.Split(' '));
        Assert.Equal("Pay with a gift card", view.Strings.Value<string>("card_open"));
        Assert.Equal(2, view.Template.Count(".exchangepay-card > *"));
        // Open, it takes the place of both steps, under a heading that says what it is.
        Assert.Equal(("picking && !carding", "!carding"), (view.Picker.Attribute("v-if"), view.Pay.Attribute("v-else-if")));
        var (open, _, _, _) = CardStep(view);
        Assert.NotNull(open.Attribute("v-else"));
        Assert.Equal("{{ tx('card_open') }}", open.TextOf(".exchangepay-card > [data-group] > h6"));
        // Neither of the two steps says a word about gift cards: what they are held to stays as it was.
        Assert.DoesNotContain("card", view.Picker.Text + view.Pay.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(view.Picker.Has("[class*=card]") || view.Pay.Has("[class*=card]"));
    }

    [Fact]
    public async Task The_fields_of_a_gift_card_are_the_ones_its_exchange_asks_for_under_the_names_the_exchange_gives_them()
    {
        var view = await RenderAsync();
        var (_, form, confirm, done) = CardStep(view);

        // With several kinds the payer says which, by the name the exchange gives its product. With one, the name is said.
        var kinds = form.Part("select#ExchangePayCardKind");
        Assert.Equal("cards.length > 1", form.Part(".exchangepay-card-row:has(select)").Attribute("v-if"));
        Assert.Equal(("chooseKind($event.target.value)", "cardBusy"), (kinds.Attribute("v-on:change"), kinds.Attribute(":disabled")));
        var option = kinds.Part("option");
        Assert.Equal(("k in cards", "k.id", "k.id", "k.id === cardChosen.id", "{{ k.name }}"),
            (option.Attribute("v-for"), option.Attribute(":key"), option.Attribute(":value"), option.Attribute(":selected"), option.Text));
        var name = form.Part("p.exchangepay-card-name");
        Assert.NotNull(name.Attribute("v-else"));
        Assert.Equal("{{ cardChosen.name }}", name.Text);
        Assert.Matches(@"cardChosen \(\) \{\s*return this\.cards\.find\(kind => kind\.id === this\.cardKind\) \|\| this\.cards\[0\] \|\| null;\s*\}", view.Script);
        // Another kind is another exchange: what was typed for the first is not sent to the second.
        Assert.Matches(@"chooseKind \(id\) \{[^}]*Object\.assign\(this, cardStart\(\)\);\s*this\.cardKind = id;\s*\}", view.Script);

        // The code always; the number only where the exchange reads a card by it; the passphrase only where a code can have one.
        var rows = form.Parts(".exchangepay-card-row:has(input)");
        Assert.Equal([null, "cardChosen.numberLabel", "cardChosen.passphrase"], rows.Select(row => row.Attribute("v-if")));
        Assert.Equal(["{{ cardChosen.codeLabel }}", "{{ cardChosen.numberLabel }}", "{{ tx('card_passphrase') }}"], rows.Select(row => row.TextOf("label")));
        Assert.Equal("Passphrase, if the code has one", view.Strings.Value<string>("card_passphrase"));
        var limits = new[] { GiftCardPayments.MaxCodeLength, GiftCardPayments.MaxNumberLength, GiftCardPayments.MaxPassphraseLength };
        var held = new[] { "cardCode", "cardNumber", "cardPassphrase" };
        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            var field = row.Part("input");
            // Every field has a label of its own that a screen reader says with it.
            Assert.Equal(field.Attribute("id"), row.Attribute("label", "for"));
            Assert.StartsWith("ExchangePayCard", field.Attribute("id"));
            // The server takes as much as the field takes, and no more.
            Assert.Equal(limits[index].ToString(System.Globalization.CultureInfo.InvariantCulture), field.Attribute("maxlength"));
            // Kept in the component as it is typed, on every keyboard, and switched off while the exchange is asked.
            Assert.Equal((held[index], $"{held[index]} = $event.target.value", "cardBusy"), (field.Attribute(":value"), field.Attribute("v-on:input"), field.Attribute(":disabled")));
            Assert.Equal("proceed", field.Attribute("v-on:keydown.enter.prevent"));
            // A code is money. No browser fills it in, corrects it, capitalises it or offers to remember it,
            // and no field has a name a form could post it under.
            Assert.Equal(("text", "off", "none", "off", "false"),
                (field.Attribute("type"), field.Attribute("autocomplete"), field.Attribute("autocapitalize"), field.Attribute("autocorrect"), field.Attribute("spellcheck")));
            Assert.Null(field.Attribute("name"));
            Assert.Null(field.Attribute("placeholder"));
            // Letters and digits of a card read from left to right in every language and are no words to translate.
            Assert.Equal(("ltr", "no"), (field.Attribute("dir"), field.Attribute("translate")));
        }
        Assert.Equal(3, form.Count("input"));
        Assert.False(view.Template.Has("form") || view.Template.Has("[v-model]") || view.Template.Has("input[type=password]"));
        // The fields are on the page only while the payer fills them in.
        Assert.False(confirm.Has("input, select") || done.Has("input, select"));

        // A phone does not zoom into a field, and a finger hits it.
        var style = Declarations(view.Style, ".exchangepay-card .exchangepay-card-field");
        Assert.Equal(("max(1rem, 16px)", "2.75rem", "start"), (style["font-size"], style["min-height"], style["text-align"]));
        Assert.All(form.Parts("input, select"), field => Assert.Contains("exchangepay-card-field", field.Attribute("class")!.Split(' ')));
        // "Continue" waits for what the exchange needs. Blanks are none of it: the server takes them out.
        var ready = Method(view, "cardReady ()");
        Assert.Contains(@"const typed = text => text.replace(/\s/g, '').length > 0;", ready);
        Assert.Contains("return !!this.cardChosen && typed(this.cardCode) && (!this.cardChosen.numberLabel || typed(this.cardNumber));", ready);
    }

    [Fact]
    public async Task Nothing_is_redeemed_before_the_payer_has_read_what_the_press_does()
    {
        var view = await RenderAsync();
        var (_, form, confirm, _) = CardStep(view);

        // The press under the fields redeems nothing. Where the exchange reads a card by its number, it asks
        // the server what the card holds; elsewhere there is nothing to ask and the question comes at once.
        var next = form.Part("button.btn-primary");
        Assert.Equal(("button", "proceed", "cardBusy || !cardReady", "{{ tx('card_continue') }}"),
            (next.Attribute("type"), next.Attribute("v-on:click"), next.Attribute(":disabled"), next.Text));
        Assert.Equal("Continue", view.Strings.Value<string>("card_continue"));
        var proceed = Method(view, "proceed (event)");
        Assert.Matches(@"if \(this\.cardBusy \|\| !this\.cardReady\) return;", proceed);
        Assert.Matches(@"if \(this\.cardChosen\.numberLabel\) this\.send\(\);\s*else this\.cardShow\('confirm'\);\s*\}$", proceed);
        // The Enter that ends a composed word is no answer.
        Assert.Contains("if (event && event.isComposing) return;", proceed);

        // The question: what the card holds, in the server's words, or that nobody knows it yet; then what
        // a redeemed card means for the payer; then the press that redeems, and the way back beside it.
        Assert.Equal(["exchangepay-card-holds", "exchangepay-card-note", "exchangepay-card-go", "exchangepay-card-back"],
            confirm.Parts("p, button").Select(part => part.Attribute("class")!.Split(' ').Last()));
        Assert.Equal("{{ cardHolds ? cardHolds.text : tx('card_unseen') }}", confirm.TextOf(".exchangepay-card-holds"));
        Assert.Equal("{{ tx('card_whole') }}", confirm.TextOf(".exchangepay-card-note"));
        Assert.Equal("What this gift card holds is known only once it is redeemed, and redeeming it cannot be undone. " +
            "If it holds an asset this invoice does not take, the store keeps it and you would have to ask the store for it.", view.Strings.Value<string>("card_unseen"));
        Assert.Equal("A gift card is redeemed whole. The store receives all it holds, also where that is more than this invoice asks for.", view.Strings.Value<string>("card_whole"));
        // The server's sentence about a card it read says the same thing about undoing.
        Assert.EndsWith("Redeeming it cannot be undone.", GiftCardPayments.ConfirmText);
        var redeem = confirm.Part("button.btn-primary");
        Assert.Equal(("button", "send", "cardBusy", "{{ tx('card_redeem') }}"), (redeem.Attribute("type"), redeem.Attribute("v-on:click"), redeem.Attribute(":disabled"), redeem.Text));
        Assert.Equal("Redeem for this invoice", view.Strings.Value<string>("card_redeem"));
        var back = confirm.Part("button.btn-link");
        Assert.Equal(("button", "cardShow('form')", "cardBusy", "{{ tx('card_change') }}"), (back.Attribute("type"), back.Attribute("v-on:click"), back.Attribute(":disabled"), back.Text));
        // What the payer has to read here is as large as the page's text and has its colour.
        foreach (var said in new[] { "holds", "note" })
            Assert.Equal("var(--btcpay-body-text)", Declarations(view.Style, $".exchangepay-card .exchangepay-card-{said}")["color"]);
        Assert.False(confirm.Has("small, .small, .text-muted, .text-secondary"));

        // The card leaves the page by these two presses and by nothing else.
        Assert.Equal(1, Regex.Matches(view.Script, @"this\.send\(\)").Count);
        Assert.Single(view.Card.Parts("button"), button => button.Attribute("v-on:click") == "send");
        // A yes is the answer to what stood on the page. The server's words about the card are kept only
        // while they stand there: away from the question they are dropped, so the next "continue" asks again.
        var send = Method(view, "async send ()");
        Assert.Contains("const holds = this.cardHolds;", send);
        Assert.Contains("const redeems = !kind.numberLabel || !!holds;", send);
        Assert.Contains("confirmAsset: holds ? holds.asset : null,", send);
        Assert.Contains("confirmAmount: holds ? holds.amount : null", send);
        Assert.Contains("if (stage !== 'confirm') this.cardHolds = null;", Method(view, "cardShow (stage)"));
        Assert.Equal(["this.cardHolds = null;", "this.cardHolds = { asset: answer.asset, amount: answer.amount, text: text };"],
            Regex.Matches(view.Script, @"this\.cardHolds = [^;]*;").Select(m => m.Value));
        // One call at a time, however often a button is pressed.
        Assert.Contains("if (this.cardBusy || !kind) return;", send);
        Assert.Matches(@"this\.cardBusy = true;[\s\S]*finally \{\s*clearTimeout\(timer\);\s*this\.cardBusy = false;\s*\}", send);
    }

    [Fact]
    public async Task A_gift_card_is_sent_to_the_invoice_s_own_endpoint_once_and_kept_nowhere()
    {
        var view = await RenderAsync();
        var send = Method(view, "async send ()");

        // To the address the server gave with the checkout's data, under the root this BTCPay Server runs at.
        Assert.Contains("await fetch((this.model.rootPath || '/') + this.info.giftCards.path, {", send);
        Assert.Contains("method: 'POST',", send);
        Assert.Contains("headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },", send);
        // The component calls the server for two things, a network and a gift card, and nobody else for anything.
        Assert.Equal(2, Regex.Matches(view.Script, @"\bfetch\(").Count);
        Assert.DoesNotMatch(@"XMLHttpRequest|sendBeacon|WebSocket|EventSource|\bimport\(|https?://", view.Script);

        // Under the names the endpoint reads, and of what was typed only what this kind of card asks for.
        var sent = Regex.Match(send, @"body: JSON\.stringify\(\{([\s\S]*?)\}\),").Groups[1].Value
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.TrimEnd(',')).ToList();
        Assert.Equal(["kind: kind.id", "code: this.cardCode", "number: kind.numberLabel ? this.cardNumber : null", "passphrase: kind.passphrase ? this.cardPassphrase : null",
            "confirmAsset: holds ? holds.asset : null", "confirmAmount: holds ? holds.amount : null"], sent);
        Assert.Equal(typeof(ExchangePayCheckoutController.GiftCardRequest).GetProperties().Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..]).Order(),
            sent.Select(line => line[..line.IndexOf(':')]).Order());

        // The page waits longer than the server can take: for its turn at the exchange, and for the two
        // things it asks the exchange at the most. A page that gave up first would say "no answer" about a card that was redeemed.
        var limit = Regex.Match(view.Script, @"const cardLimit = (\d+);");
        Assert.True(limit.Success);
        var longest = GiftCardPayments.TurnLimit + GiftCardPayments.CallLimit + GiftCardPayments.CallLimit;
        Assert.True(int.Parse(limit.Groups[1].Value) >= longest.TotalMilliseconds + 15000, limit.Value);
        Assert.Contains("const timer = setTimeout(() => limit.abort(), cardLimit);", send);
        Assert.Contains("signal: limit.signal", send);

        // What was typed lives in the component and nowhere else: not in the browser's stores, not in the
        // address of the page, not in its console.
        Assert.DoesNotMatch(@"localStorage|sessionStorage|indexedDB|document\.cookie|console\.|history\.|location\.|window\.name|postMessage", view.Script);
        Assert.DoesNotContain("v-html", view.Template.Html);
        // It leaves the page with the answer that says the card is gone or may be, when the payer picks
        // another kind of card, and when the step is opened or left.
        var start = "const cardStart = () => ({ cardStage: 'form', cardCode: '', cardNumber: '', cardPassphrase: '', cardError: null, cardHolds: null, cardResult: null });";
        Assert.Contains(start, view.Script);
        Assert.Contains("cardOpen: false, cardKind: null, cardBusy: false, ...cardStart() };", view.Script);
        foreach (var method in new[] { "openCard ()", "closeCard ()", "chooseKind (id)" })
            Assert.Contains("Object.assign(this, cardStart());", Method(view, method));
        Assert.Contains("Object.assign(this, cardStart(), { cardResult: { outcome: outcome, text: text } });", Method(view, "answered (answer, redeems)"));
    }

    [Fact]
    public async Task What_became_of_a_card_is_said_in_the_server_s_words_and_no_answer_is_never_told_as_nothing_happened()
    {
        var view = await RenderAsync();
        var (_, form, _, done) = CardStep(view);
        var send = Method(view, "async send ()");
        var answered = Method(view, "answered (answer, redeems)");

        // The server answers in words for the payer whatever the status of its answer is: the words are read
        // from every answer, and an answer that cannot be read is no answer.
        Assert.Matches(@"answer = await response\.json\(\);\s*\} catch \(e\) \{[^}]*\} finally \{", send);
        Assert.DoesNotContain("response.ok", send);
        Assert.Matches(@"\}\s*this\.answered\(answer, redeems\);\s*\}$", send);
        Assert.Contains("const outcome = answer && typeof answer.outcome === 'string' ? answer.outcome : '';", answered);
        Assert.Contains("const text = answer && typeof answer.text === 'string' ? answer.text : '';", answered);

        // The three things an answer can be. What the card holds, to say yes to: kept as it came, so the yes
        // names exactly what the server said.
        Assert.Matches(@"if \(text && outcome === 'confirm' && answer\.asset && answer\.amount\) \{[^}]*\{ asset: answer\.asset, amount: answer\.amount, text: text \};\s*this\.cardShow\('confirm'\);\s*\}", answered);
        // The card is gone or may be: the outcome is shown and what was typed is dropped.
        Assert.Matches(@"\} else if \(text && \(outcome === 'credited' \|\| outcome === 'kept' \|\| outcome === 'unknown'\)\) \{[\s\S]*this\.cardShow\('done'\);", answered);
        // Only a credited card changes the invoice: the page around the component is asked to read it again.
        Assert.Contains("if (outcome === 'credited' && this.$root && typeof this.$root.fetchData === 'function') this.$root.fetchData();", answered);
        Assert.Equal(1, Regex.Matches(answered, @"fetchData\(\)").Count);
        // Anything else: the server's sentence over the fields, which keep what was typed.
        Assert.Matches(@"\} else \{[^}]*this\.cardError = text \|\| this\.tx\(redeems \? 'card_no_answer' : 'card_unread'\);\s*this\.cardShow\('form'\);\s*\}\s*\}$", answered);
        // The names of the outcomes are the server's.
        foreach (var outcome in new[] { GiftCardOutcome.Confirm, GiftCardOutcome.Credited, GiftCardOutcome.Kept, GiftCardOutcome.Unknown })
            Assert.Contains($"outcome === '{outcome.ToString().ToLowerInvariant()}'", answered);
        Assert.Equal(6, Enum.GetValues<GiftCardOutcome>().Length);

        // Without an answer to a call that could redeem, the card may be gone. The payer is told what to
        // look for and that trying again is safe; "nothing was redeemed" is said only of a call that could not redeem.
        Assert.Equal("No answer came back. If the gift card was redeemed, the payment shows on this invoice shortly. You can enter the card again: it is not redeemed a second time.",
            view.Strings.Value<string>("card_no_answer"));
        Assert.Equal("No answer came back, and nothing was redeemed. Please try again.", view.Strings.Value<string>("card_unread"));

        // The sentence that turned an entry down stands first in the form, as an alert.
        var error = form.Part(".exchangepay-card-error");
        Assert.Equal(("cardError", "alert", "{{ cardError }}"), (error.Attribute("v-if"), error.Attribute("role"), error.Text));
        Assert.Contains("alert-danger", error.Attribute("class")!.Split(' '));
        Assert.Equal("exchangepay-card-error", form.Parts("[class]").First().Attribute("class")!.Split(' ').First());
        Assert.Equal(1, form.Count(".alert"));

        // The outcome: green only where the invoice got the payment. A card the store holds, or one nobody
        // knows the fate of yet, is no success.
        var result = done.Part(".exchangepay-card-result");
        Assert.Equal(("cardResult.outcome === 'credited' ? 'alert-success' : 'alert-warning'", "alert", "{{ cardResult.text }}"), (result.Attribute(":class"), result.Attribute("role"), result.Text));
        Assert.Equal("exchangepay-card-result alert", result.Attribute("class"));
        Assert.Equal([("cardShow('form')", "{{ tx('card_another') }}"), ("closeCard", "{{ tx('card_back') }}")],
            done.Parts("button").Select(button => (button.Attribute("v-on:click")!, button.Text)));
        Assert.Equal(("Enter another gift card", "Back"), (view.Strings.Value<string>("card_another"), view.Strings.Value<string>("card_back")));

        // The step is the invoice's, not a payment method's. A payer who looks at another asset while a card
        // is being redeemed is still told what became of it: the news of the payment method leaves the step alone.
        var moved = Regex.Match(view.Script, @"now\.paymentMethodId !== before\.paymentMethodId\) \{([\s\S]*?)\} else if").Groups[1].Value;
        Assert.Contains("this.choosing = false;", moved);
        Assert.DoesNotMatch(@"this\.card|cardStart", moved);
        Assert.DoesNotContain("paymentMethodId", send + answered);
    }

    [Fact]
    public async Task The_step_for_a_gift_card_is_used_with_a_finger_a_keyboard_and_a_screen_reader()
    {
        var view = await RenderAsync();
        var (open, form, confirm, done) = CardStep(view);

        // Who does not see the sign in the button hears that the exchange is being asked. The element is on
        // the page before its words, whatever the step shows.
        var status = open.Part(".exchangepay-card > [data-group] > .exchangepay-card-status");
        Assert.Equal(("status", "polite", "{{ cardBusy ? tx('card_busy') : '' }}"), (status.Attribute("role"), status.Attribute("aria-live"), status.Text));
        Assert.Contains("visually-hidden", status.Attribute("class")!.Split(' '));
        Assert.Equal("The exchange is being asked about the gift card …", view.Strings.Value<string>("card_busy"));
        // The sign itself is for the eye only, in the button that was pressed.
        foreach (var pressed in new[] { form.Part("button.btn-primary"), confirm.Part("button.btn-primary") })
            Assert.Equal(("cardBusy", "true"), (pressed.Attribute(".spinner-border", "v-if"), pressed.Attribute(".spinner-border", "aria-hidden")));

        // Every button is a button, as large as a finger, and none can be pressed while the exchange is asked.
        var buttons = view.Card.Parts("button");
        Assert.Equal(7, buttons.Count);
        Assert.All(buttons, button => Assert.Equal("button", button.Attribute("type")));
        Assert.All(buttons, button => Assert.Single(button.Attribute("class")!.Split(' '), c => c is "exchangepay-card-open" or "exchangepay-card-go" or "exchangepay-card-back"));
        foreach (var kind in new[] { "open", "go", "back" })
            Assert.Equal("2.75rem", Declarations(view.Style, $".exchangepay-card .exchangepay-card-{kind}")["min-height"]);
        Assert.All(form.Parts("button").Concat(confirm.Parts("button")), button => Assert.StartsWith("cardBusy", button.Attribute(":disabled")));
        // After the outcome nothing is on its way.
        Assert.All(done.Parts("button"), button => Assert.Null(button.Attribute(":disabled")));
        // The way out of the step is the same word wherever it stands, and takes what was typed with it.
        Assert.Equal(2, view.Card.Parts("button").Count(button => button.Attribute("v-on:click") == "closeCard" && button.Text == "{{ tx('card_back') }}"));
        Assert.Matches(@"closeCard \(\) \{[^}]*Object\.assign\(this, cardStart\(\)\);\s*this\.cardOpen = false;\s*this\.focusStep\(\);\s*\}", view.Script);

        // A long word of any language takes another line instead of leaving the box.
        foreach (var sentence in new[] { "label", "name", "holds", "note", "error", "result" })
            Assert.Equal("break-word", Declarations(view.Style, $".exchangepay-card .exchangepay-card-{sentence}")["overflow-wrap"]);
        // One layout for every width, as in the other steps: nothing of the step asks for more room than a finger's 44px.
        var rules = Rules(view.Style).Where(rule => rule.Selectors.Any(selector => selector.StartsWith(".exchangepay-card ", StringComparison.Ordinal))).ToList();
        Assert.True(rules.Count >= 8);
        var declared = rules.SelectMany(rule => rule.Declarations).ToList();
        Assert.DoesNotContain(declared, d => Regex.IsMatch(d.Value, @"\d(vw|vh|vmin|vmax)\b") || d.Key is "position" or "white-space" or "overflow-x" or "opacity");
        Assert.All(declared.Where(d => d.Key is "width" or "min-width" or "flex-basis" or "height" or "min-height"), size => Assert.Equal("2.75rem", size.Value));
    }
}
