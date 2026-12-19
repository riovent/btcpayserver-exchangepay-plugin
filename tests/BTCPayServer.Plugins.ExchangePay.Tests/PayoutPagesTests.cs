using System.Globalization;
using System.Text.RegularExpressions;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payout pages: the page "Send from an exchange
/// account", the list of a store's payout withdrawals, the page of one with a person's decisions, and what
/// the Settlement page says about them. Every press goes through the page as a browser would send it.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private static UIExchangePayPayoutsController PayoutPage(Setup setup, string store = Store)
    {
        setup.Host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = "payer@example.com", [User] = "owner@example.com" };
        return Pages.Arm(new UIExchangePayPayoutsController(setup.Host.Get<PayoutPages>(), setup.Payouts, new PlainLocalizer()), store);
    }

    private static async Task<(PayoutSendViewModel Model, RenderedView View)> SendPageAsync(Setup setup, params string[] payoutIds)
    {
        var controller = PayoutPage(setup);
        var result = await controller.Send(payoutIds);
        return (Pages.Model<PayoutSendViewModel>(result), await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Send), result));
    }

    private static async Task<(PayoutWithdrawalViewModel Model, RenderedView View)> WithdrawalPageAsync(Setup setup, string rowId,
        IActionResult? result = null, UIExchangePayPayoutsController? controller = null)
    {
        controller ??= PayoutPage(setup);
        result ??= await controller.Withdrawal(rowId);
        return (Pages.Model<PayoutWithdrawalViewModel>(result), await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Withdrawal), result));
    }

    private static async Task<(PayoutWithdrawalsViewModel Model, RenderedView View)> ListPageAsync(Setup setup)
    {
        var controller = PayoutPage(setup);
        var result = await controller.Withdrawals();
        return (Pages.Model<PayoutWithdrawalsViewModel>(result), await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Withdrawals), result));
    }

    /// <summary>
    /// What a browser would post from the Send page as it was rendered: the hidden figures, the radio that
    /// is checked and the boxes that are ticked, bound by their names the way the model binder binds them.
    /// </summary>
    private static PayoutSendInput Posted(RenderedView view, Action<PayoutSendInput>? change = null)
    {
        var input = new PayoutSendInput();
        PayoutSendItemInput Item(int i)
        {
            while (input.Payouts.Count <= i)
                input.Payouts.Add(new PayoutSendItemInput());
            return input.Payouts[i];
        }
        foreach (var field in view.Parts("#SendForm input[name]"))
        {
            var type = field.Attribute("type");
            if (type is "radio" or "checkbox" && field.Attribute("checked") is null)
                continue;
            var name = field.Attribute("name")!;
            if (name == "__RequestVerificationToken")
                continue;
            var value = field.Attribute("value");
            var offer = Regex.Match(name, @"^Payouts\[(\d+)\]\.Offers\[(\d+)\]\.(\w+)$");
            if (offer.Success)
            {
                var item = Item(int.Parse(offer.Groups[1].Value, CultureInfo.InvariantCulture));
                var j = int.Parse(offer.Groups[2].Value, CultureInfo.InvariantCulture);
                while (item.Offers.Count <= j)
                    item.Offers.Add(new PayoutSendOfferInput());
                switch (offer.Groups[3].Value)
                {
                    case "AccountId": item.Offers[j].AccountId = value; break;
                    case "Fee": item.Offers[j].Fee = value; break;
                    case "Total": item.Offers[j].Total = value; break;
                    default: Assert.Fail("The form posts a field the page does not read: " + name); break;
                }
                continue;
            }
            var own = Regex.Match(name, @"^Payouts\[(\d+)\]\.(\w+)$");
            Assert.True(own.Success, "The form posts a field the page does not read: " + name);
            var payout = Item(int.Parse(own.Groups[1].Value, CultureInfo.InvariantCulture));
            switch (own.Groups[2].Value)
            {
                case "PayoutId": payout.PayoutId = value; break;
                case "Amount": payout.Amount = value; break;
                case "Destination": payout.Destination = value; break;
                case "AccountId": payout.AccountId = value; break;
                case "LookedAtHistory": payout.LookedAtHistory = value == "true"; break;
                default: Assert.Fail("The form posts a field the page does not read: " + name); break;
            }
        }
        change?.Invoke(input);
        return input;
    }

    /// <summary>What a table of facts says next to a label.</summary>
    private static string FactOf(RenderedView view, string table, string label) =>
        view.Parts(table + " tr").Single(row => row.Has("th") && row.TextOf("th") == label).TextOf("td");

    // ---- The Send page ------------------------------------------------------------------------------

    [Fact]
    public async Task The_Send_page_shows_what_leaves_and_where_it_goes_and_a_press_writes_the_withdrawal()
    {
        var setup = await SetupAsync();
        await AddPoolAsync(setup, 10m);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        var offer = Assert.Single(payout.Offers);
        Assert.Equal((setup.Account.Id, 1m, 26m, 10m), (offer.AccountId, offer.Fee, offer.Total, offer.PoolAmount));
        Assert.Equal(setup.Account.Id, payout.ChosenAccountId);
        var card = view.Part("#Payout-0");
        Assert.Equal("25 USDT", FactOf(view, "#Payout-0 table", "The recipient receives"));
        Assert.Contains("Tron", FactOf(view, "#Payout-0 table", "Network"));
        Assert.Equal(TronAddress, FactOf(view, "#Payout-0 table", "Address"));
        Assert.Equal("p1", FactOf(view, "#Payout-0 table", "Payout"));
        Assert.Contains($"{setup.Account.View.Label} (OKX): fee 1 USDT, 26 USDT leaves the account. 10 USDT of it comes out of the settlement pool.", card.Text);
        Assert.DoesNotContain("Memo", card.Text);
        Assert.Contains("The recipient receives exactly the payout's amount.", view.TextOf("#WhoPays"));
        Assert.Contains("New: tested against simulated exchanges only. Start with small payouts and look at the first ones.", view.TextOf("#PayoutsExperimental"));
        Assert.Contains("Send the first payout from each exchange to an address of your own and compare what arrives with what was sent.", view.TextOf("#PayoutsExperimental"));
        Assert.Equal("Send 1 payout", view.TextOf("#Send"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/send", view.Attribute("#SendForm", "action"));
        Assert.False(view.Has("#NotSendable"));
        Assert.Empty(view.DeadEnds);
        // Nothing is written by looking.
        Assert.Empty(await RowsAsync());
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);

        var controller = PayoutPage(setup);
        var sent = Pages.Redirect(await controller.SendPayouts(Posted(view)), nameof(UIExchangePayPayoutsController.Withdrawal));
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(row.Id, sent.RouteValues!["rowId"]);
        Assert.Equal("The withdrawal is written and is sent now.", Pages.StatusText(controller));
        Assert.Equal((Pages.UserId, 25m, 1m, 10m, setup.Account.Id), (row.StartedBy, row.PayoutAmount, row.ConfirmedFee, row.PoolAmount, row.AccountId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        // The address BTCPay's payouts page redirects to is this page's.
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/send", ExchangePayPayoutHandler.SendPath(Store));
    }

    [Fact]
    public async Task The_Send_page_proposes_the_lowest_fee_and_sends_from_the_account_the_person_chooses()
    {
        var setup = await SetupAsync();
        var cheaper = await AddPayingAsync(setup.Host, Store, "whitebit", 1000m, fake =>
            fake.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 0.5m, withdrawMin: 5m, withdrawPrecision: 2), uid: "uid-cheaper");
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.Equal([cheaper.Id, setup.Account.Id], payout.Offers.Select(o => o.AccountId));
        Assert.Equal(cheaper.Id, payout.ChosenAccountId);
        Assert.Equal(cheaper.Id, view.Attribute("#Payout-0 input[type=radio][checked]", "value"));
        Assert.Equal(2, view.Count("#Payout-0 input[type=radio]"));

        // The person chooses the other account: its figures are the ones the press carries.
        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.SendPayouts(Posted(view, input => input.Payouts[0].AccountId = setup.Account.Id)),
            nameof(UIExchangePayPayoutsController.Withdrawal));
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((setup.Account.Id, 1m), (row.AccountId, row.ConfirmedFee));
    }

    /// <summary>A paying account whose exchange offers USDT on one network, and what it says about a memo there.</summary>
    private Task<Setup> OneNetworkAsync(string network, bool? exchangeSays, string exchange = "okx") =>
        SetupAsync(exchange, configure: fake => fake.ClearNetworks()
            .Offer("USDT", network, network == "ton" ? "TON" : "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, memoRequired: exchangeSays));

    private static string WithMemo(string network) => (network == "ton" ? "ton:" + TonAddress : Destination) + "?memo=778899";

    private static async Task OwnerSaysAsync(Setup setup, string network, bool? memo)
    {
        if (memo is not null)
            Assert.Empty(await setup.Host.Settings.ChangeNamesAsync(Store, n => n.Networks[network] = new NetworkNameSettings { Memo = memo }));
    }

    [Fact]
    public async Task A_memo_on_a_network_where_none_is_known_is_warned_about_and_sent_as_it_was_given()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, WithMemo("tron"));

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        Assert.True(Assert.Single(payout.Offers).MemoNotExpected);
        Assert.True(payout.MemoNotExpected);
        Assert.Equal("778899", FactOf(view, "#Payout-0 table", "Memo"));
        Assert.Equal(string.Format(PayoutPages.MemoNotExpectedText, payout.Network), view.TextOf("#Payout-0 .payout-memo-warning"));
        Assert.StartsWith("No memo is known on Tron", view.TextOf("#Payout-0 .payout-memo-warning"));
        Assert.Empty(view.DeadEnds);

        // A warning and no refusal: the press sends the address and the memo as the payout names them.
        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.SendPayouts(Posted(view)), nameof(UIExchangePayPayoutsController.Withdrawal));
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((TronAddress, "778899"), (row.Address, row.Memo));
        await PassAsync(setup);
        var request = Assert.Single(Withdrawals(setup));
        Assert.Equal((TronAddress, "778899"), (request.Address, request.Memo));
    }

    [Theory]
    [InlineData("tron", null, null)]
    [InlineData("tron", false, null)]
    [InlineData("tron", null, false)]
    // The plugin's list knows a memo on TON; the store's own names say otherwise and come first.
    [InlineData("ton", null, false)]
    [InlineData("ton", false, false)]
    public async Task A_memo_is_warned_about_where_neither_the_exchange_nor_the_names_know_one_on_the_network(string network, bool? exchangeSays, bool? ownerSays)
    {
        var setup = await OneNetworkAsync(network, exchangeSays);
        await OwnerSaysAsync(setup, network, ownerSays);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, WithMemo(network));

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        Assert.True(payout.MemoNotExpected);
        Assert.Equal(string.Format(PayoutPages.MemoNotExpectedText, payout.Network), view.TextOf("#Payout-0 .payout-memo-warning"));
    }

    [Theory]
    // The exchange asks for one there.
    [InlineData("tron", true, null)]
    [InlineData("ton", true, false)]
    // The store's own names know one.
    [InlineData("tron", null, true)]
    [InlineData("tron", false, true)]
    // The plugin's list knows one. An exchange that asks for none does not say that the network takes none.
    [InlineData("ton", null, null)]
    [InlineData("ton", false, null)]
    public async Task A_memo_is_not_warned_about_where_the_exchange_or_the_names_know_one_on_the_network(string network, bool? exchangeSays, bool? ownerSays)
    {
        var setup = await OneNetworkAsync(network, exchangeSays);
        await OwnerSaysAsync(setup, network, ownerSays);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, WithMemo(network));

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        Assert.False(Assert.Single(payout.Offers).MemoNotExpected);
        Assert.False(payout.MemoNotExpected);
        Assert.Equal("778899", FactOf(view, "#Payout-0 table", "Memo"));
        Assert.False(view.Has(".payout-memo-warning"));
    }

    [Theory]
    [InlineData("tron")]
    [InlineData("ton")]
    public async Task A_payout_without_a_memo_is_never_warned_about_one(string network)
    {
        var setup = await OneNetworkAsync(network, exchangeSays: null);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, network == "ton" ? "ton:" + TonAddress : Destination);

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        Assert.False(payout.MemoNotExpected);
        Assert.False(view.Has(".payout-memo-warning"));
    }

    [Fact]
    public async Task A_memo_one_of_the_accounts_that_can_pay_knows_on_the_network_is_not_warned_about()
    {
        var setup = await OneNetworkAsync("tron", exchangeSays: null);
        var knows = await AddPayingAsync(setup.Host, Store, "whitebit", 1000m, fake =>
            fake.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 0.5m, withdrawMin: 5m, withdrawPrecision: 2, memoRequired: true), uid: "uid-knows");
        setup.Gateway.Put(Store, "p1", "USDT", 25m, WithMemo("tron"));

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.Equal([(knows.Id, false), (setup.Account.Id, true)], payout.Offers.Select(o => (o.AccountId, o.MemoNotExpected)));
        Assert.False(payout.MemoNotExpected);
        Assert.False(view.Has(".payout-memo-warning"));
    }

    [Fact]
    public async Task Each_payout_on_the_Send_page_has_its_own_warning_about_its_memo()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "plain", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "memo", "USDT", 30m, WithMemo("tron"));

        var (model, view) = await SendPageAsync(setup, "plain", "memo");

        Assert.Equal([("plain", false), ("memo", true)], model.Payouts.Select(p => (p.PayoutId, p.MemoNotExpected)));
        Assert.False(view.Has("#Payout-0 .payout-memo-warning"));
        Assert.True(view.Has("#Payout-1 .payout-memo-warning"));
        Assert.Equal(1, view.Count(".payout-memo-warning"));
    }

    [Fact]
    public async Task The_Send_page_lists_a_payout_that_cannot_be_sent_with_its_reason()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "paid", "USDT", 25m, Destination, PayoutState.Completed);
        setup.Gateway.Put("another-store", "theirs", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "big", "USDT", 5000m, Destination);
        setup.Gateway.Put(Store, "small", "USDT", 1m, Destination);
        var started = await StartAsync(setup, "running", 25m);

        var (model, view) = await SendPageAsync(setup, "paid", "theirs", "nowhere", "big", "small", "running", "paid", " ");

        Assert.Equal(["paid", "theirs", "nowhere", "big", "small", "running"], model.Payouts.Select(p => p.PayoutId));
        Assert.DoesNotContain(model.Payouts, p => p.CanSend);
        string Reason(string id) => model.Payouts.Single(p => p.PayoutId == id).Reason!;
        Assert.Equal(PayoutWithdrawals.NotAwaitingPaymentText, Reason("paid"));
        // A payout of another store is no more than one that does not exist.
        Assert.Equal(PayoutWithdrawals.PayoutGoneText, Reason("theirs"));
        Assert.Null(model.Payouts.Single(p => p.PayoutId == "theirs").Amount);
        Assert.Equal(PayoutWithdrawals.PayoutGoneText, Reason("nowhere"));
        Assert.Equal(PayoutPages.NoAccountCanPayText, Reason("big"));
        Assert.Equal(PayoutPages.NoAccountCanPayText, Reason("small"));
        Assert.Equal(started.RowId, model.Payouts.Single(p => p.PayoutId == "running").WithdrawalId);
        // The account says why it cannot pay each of them.
        var big = Assert.Single(model.Payouts.Single(p => p.PayoutId == "big").Refusals);
        var small = Assert.Single(model.Payouts.Single(p => p.PayoutId == "small").Refusals);
        Assert.NotEqual(big.Reason, small.Reason);
        Assert.All(new[] { big, small }, refusal => Assert.Equal((setup.Account.View.Label, "OKX"), (refusal.AccountLabel, refusal.ExchangeName)));

        Assert.False(view.Has("#SendForm"));
        Assert.False(view.Has("#PayoutsExperimental"));
        Assert.Equal(6, view.Count("#NotSendable > li"));
        Assert.Contains(big.Reason, view.TextOf("#NotSendable"));
        Assert.Contains(small.Reason, view.TextOf("#NotSendable"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{started.RowId}", view.Attribute("#NotSendable a", "href"));
        Assert.Empty(view.DeadEnds);
        Assert.Single(await RowsAsync());
    }

    [Fact]
    public async Task The_Send_page_says_so_when_no_account_of_the_store_may_pay_payouts()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = false");
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        var (model, view) = await SendPageAsync(setup, "p1");

        Assert.Equal(PayoutPages.NoAccountPaysText, Assert.Single(model.Payouts).Reason);
        Assert.Contains(PayoutPages.NoAccountPaysText, view.TextOf("#NotSendable"));
        Assert.False(view.Has("#SendForm"));

        // Nothing was chosen at all.
        var (_, empty) = await SendPageAsync(setup);
        Assert.True(empty.Has("#NoPayouts"));
        Assert.False(empty.Has("#SendForm"));
        Assert.False(empty.Has("#NotSendable"));
    }

    [Fact]
    public async Task A_press_with_figures_that_changed_writes_nothing_and_shows_the_new_ones()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1");

        // The exchange raises its fee between the look and the press.
        setup.Account.Exchange.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 2m, withdrawMin: 5m, withdrawPrecision: 2);
        var controller = PayoutPage(setup);
        var result = await controller.SendPayouts(Posted(view));

        var model = Pages.Model<PayoutSendViewModel>(result);
        var payout = Assert.Single(model.Payouts);
        Assert.Equal(PayoutPages.ChangedText, payout.Note);
        Assert.Equal((2m, 27m), (payout.Offers.Single().Fee, payout.Offers.Single().Total));
        Assert.Empty(model.Started);
        Assert.Empty(await RowsAsync());
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        var again = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.SendPayouts), result);
        Assert.Contains(PayoutPages.ChangedText, again.TextOf("#Payout-0 .payout-note"));
        Assert.Contains("fee 2 USDT, 27 USDT leaves the account.", again.TextOf("#Payout-0"));

        // The press on what the page shows now is taken.
        Pages.Redirect(await PayoutPage(setup).SendPayouts(Posted(again)), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(2m, Assert.Single(await RowsAsync()).ConfirmedFee);
    }

    [Fact]
    public async Task A_press_that_carries_another_amount_or_address_or_no_account_writes_nothing()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1");

        async Task<string?> NoteAsync(Action<PayoutSendInput> change) =>
            Assert.Single(Pages.Model<PayoutSendViewModel>(await PayoutPage(setup).SendPayouts(Posted(view, change))).Payouts).Note;

        Assert.Equal(PayoutPages.ChangedText, await NoteAsync(input => input.Payouts[0].Amount = "24"));
        Assert.Equal(PayoutPages.ChangedText, await NoteAsync(input => input.Payouts[0].Amount = "25,0"));
        Assert.Equal(PayoutPages.ChangedText, await NoteAsync(input => input.Payouts[0].Destination = "ethereum:0x52908400098527886E0F7030069857D2E4169EE7"));
        Assert.Equal(PayoutPages.ChangedText, await NoteAsync(input => input.Payouts[0].Offers[0].Total = "25"));
        Assert.Equal(PayoutPages.ChooseAccountText, await NoteAsync(input => input.Payouts[0].AccountId = null));
        Assert.Equal(PayoutPages.ChooseAccountText, await NoteAsync(input => input.Payouts[0].AccountId = "an-account-the-page-did-not-offer"));
        Assert.Empty(await RowsAsync());

        // A press that carries nothing leads to the list.
        Pages.Redirect(await PayoutPage(setup).SendPayouts(new PayoutSendInput()), nameof(UIExchangePayPayoutsController.Withdrawals));
        Pages.Redirect(await PayoutPage(setup).SendPayouts(null), nameof(UIExchangePayPayoutsController.Withdrawals));
    }

    [Fact]
    public async Task A_payout_settled_as_not_sent_is_sent_again_only_with_the_look_at_the_history_ticked()
    {
        var setup = await SetupAsync();
        var earlier = await NotSentAsync(setup);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        setup.Money.SetBalance("USDT", 1000m);

        var (model, view) = await SendPageAsync(setup, "p1");

        var payout = Assert.Single(model.Payouts);
        Assert.True(payout.CanSend);
        Assert.Equal("OKX", payout.EarlierExchange);
        Assert.StartsWith($"A withdrawal for this payout was requested from {setup.Account.View.Label} on ", payout.EarlierSentence);
        Assert.EndsWith("and settled as not sent by owner@example.com. Sending again pays the recipient twice if that withdrawal happened after all.", payout.EarlierSentence);
        Assert.Contains("I have looked at the withdrawal history of OKX", view.TextOf("#Payout-0 .payout-earlier"));
        Assert.Null(view.Attribute("#Looked-0", "checked"));

        // Without the tick nothing is written, and the page says what is missing.
        var controller = PayoutPage(setup);
        var result = await controller.SendPayouts(Posted(view));
        var refused = Assert.Single(Pages.Model<PayoutSendViewModel>(result).Payouts);
        Assert.Equal(string.Format(PayoutWithdrawals.HistoryText, "OKX"), refused.Note);
        Assert.Equal(earlier.Id, Assert.Single(await RowsAsync()).Id);

        // With it, a second withdrawal is written.
        var again = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.SendPayouts), result);
        Pages.Redirect(await PayoutPage(setup).SendPayouts(Posted(again, input => input.Payouts[0].LookedAtHistory = true)),
            nameof(UIExchangePayPayoutsController.Withdrawal));
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(PayoutWithdrawalState.Queued, rows.Single(r => r.Id != earlier.Id).State);

        // The new withdrawal's page names the earlier one.
        var (page, pageView) = await WithdrawalPageAsync(setup, rows.Single(r => r.Id != earlier.Id).Id);
        Assert.Equal(earlier.Id, Assert.Single(page.Others).Id);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{earlier.Id}", pageView.Attribute("#Others a", "href"));
    }

    [Fact]
    public async Task Several_payouts_are_written_one_by_one_and_what_was_not_written_is_shown_again()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "p2", "USDT", 40m, Destination);
        setup.Gateway.Put(Store, "p3", "USDT", 15m, Destination);

        var (model, view) = await SendPageAsync(setup, "p1", "p2", "p3");
        Assert.Equal(3, model.Sendable.Count());
        Assert.Equal("Send 3 payouts", view.TextOf("#Send"));

        // The second payout is cancelled in BTCPay between the look and the press.
        setup.Gateway.Change("p2", p => p with { State = PayoutState.Cancelled });
        var controller = PayoutPage(setup);
        var result = await controller.SendPayouts(Posted(view));

        var after = Pages.Model<PayoutSendViewModel>(result);
        Assert.Equal(["p1", "p3"], (await RowsAsync()).Select(r => r.PayoutId).Order());
        var left = Assert.Single(after.Payouts);
        Assert.Equal(("p2", PayoutWithdrawals.NotAwaitingPaymentText, PayoutWithdrawals.NotAwaitingPaymentText), (left.PayoutId, left.Reason, left.Note));
        Assert.Equal(2, after.Started.Count);
        var rendered = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.SendPayouts), result);
        Assert.Equal(2, rendered.Count("#Started a"));
        Assert.Contains($"25 USDT from {setup.Account.View.Label}", rendered.TextOf("#Started"));
        Assert.False(rendered.Has("#SendForm"));
        Assert.Empty(rendered.DeadEnds);

        // All of them written: the list.
        setup.Gateway.Put(Store, "p4", "USDT", 10m, Destination);
        setup.Gateway.Put(Store, "p5", "USDT", 11m, Destination);
        var (_, both) = await SendPageAsync(setup, "p4", "p5");
        var second = PayoutPage(setup);
        Pages.Redirect(await second.SendPayouts(Posted(both)), nameof(UIExchangePayPayoutsController.Withdrawals));
        Assert.Equal("2 withdrawals are written. They are sent one after the other.", Pages.StatusText(second));
        Assert.Equal(4, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task The_Send_page_takes_twenty_payouts_and_says_how_many_it_left_out()
    {
        var setup = await SetupAsync();
        var ids = Enumerable.Range(1, 23).Select(i => $"p{i:D2}").ToArray();
        foreach (var id in ids)
            setup.Gateway.Put(Store, id, "USDT", 6m, Destination);

        var (model, view) = await SendPageAsync(setup, ids);

        Assert.Equal((20, 3), (model.Payouts.Count, model.LeftOut));
        Assert.Equal(ids.Take(20), model.Payouts.Select(p => p.PayoutId));
        Assert.Contains("3 more payouts were chosen.", view.TextOf("#LeftOut"));
        Assert.Equal("Send 20 payouts", view.TextOf("#Send"));
    }

    // ---- The withdrawal's page ----------------------------------------------------------------------

    [Fact]
    public async Task A_withdrawal_that_waits_can_be_taken_back_from_its_page_and_shows_no_other_decision()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);

        var (model, view) = await WithdrawalPageAsync(setup, started.RowId!);

        Assert.True(model.CanTakeBack);
        Assert.False(model.CanSayHappened || model.CanSayNotHappened || model.CanSayFailedAtExchange || model.CanSayLeft || model.CanNote);
        Assert.True(model.Refreshes);
        Assert.Contains("http-equiv=\"refresh\"", view.Section("PageHeadContent"));
        Assert.True(view.Has("#TakeBackForm"));
        Assert.False(view.Has("#HappenedForm") || view.Has("#LeftForm") || view.Has("#WentNowhere") || view.Has("#Noted"));
        Assert.Equal("Waits to be sent", view.TextOf("#WithdrawalState"));
        Assert.Equal("25 USDT", FactOf(view, "#WithdrawalFacts", "The recipient receives"));
        Assert.Contains(TronAddress, FactOf(view, "#WithdrawalFacts", "Sent to"));
        Assert.Equal($"{setup.Account.View.Label} (OKX)", FactOf(view, "#WithdrawalFacts", "Paid from"));
        Assert.Equal("25 USDT the exchange adds its fee to this", FactOf(view, "#WithdrawalFacts", "Asked of the exchange"));
        Assert.Equal("1 USDT", FactOf(view, "#WithdrawalFacts", "Fee that was confirmed"));
        Assert.Equal("26 USDT", FactOf(view, "#WithdrawalFacts", "Confirmed to leave the account"));
        Assert.Equal("In progress", FactOf(view, "#WithdrawalFacts", "In BTCPay"));
        Assert.Equal("owner@example.com", FactOf(view, "#WithdrawalFacts", "Started by"));
        Assert.Contains("Send the payout, owner@example.com", view.TextOf("#Decisions"));
        Assert.Empty(view.DeadEnds);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{started.RowId}", ExchangePayPayoutHandler.WithdrawalPath(Store, started.RowId!));

        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.TakeBack(started.RowId!, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is taken back. Nothing was sent.", Pages.StatusText(controller));
        Assert.Equal(PayoutWithdrawalState.TakenBack, (await RowAsync(started.RowId!)).State);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);

        (model, view) = await WithdrawalPageAsync(setup, started.RowId!);
        Assert.False(model.HasDecision || model.Refreshes);
        Assert.False(view.Has("#Decide"));
        Assert.Null(view.Section("PageHeadContent") is { } head && head.Contains("refresh") ? head : null);
        Assert.Equal("Taken back", view.TextOf("#WithdrawalState"));
        Assert.Contains("Take the withdrawal back, payer@example.com", view.TextOf("#Decisions"));

        // A second press says what the row is now.
        var late = PayoutPage(setup);
        Pages.Redirect(await late.TakeBack(started.RowId!, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(PayoutWithdrawals.NotOpenText, Pages.StatusText(late));
    }

    [Fact]
    public async Task A_withdrawal_of_another_store_is_not_found()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Host.Stores.Put(new BTCPayServer.Data.StoreData { Id = "another-store" });

        var other = PayoutPage(setup, "another-store");
        Assert.IsType<NotFoundResult>(await other.Withdrawal(started.RowId!));
        Assert.IsType<NotFoundResult>(await PayoutPage(setup).Withdrawal("no-such-row"));
        Pages.Redirect(await other.TakeBack(started.RowId!, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(PayoutWithdrawalState.Queued, (await RowAsync(started.RowId!)).State);
        Assert.False(Pages.Model<PayoutWithdrawalsViewModel>(await other.Withdrawals()).Any);
    }

    [Fact]
    public async Task A_withdrawal_without_an_answer_offers_its_decisions_only_once_they_are_open()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);

        // Minutes after the request the plugin is still looking: no decision, and the page loads itself again.
        var (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.False(model.HasDecision);
        Assert.True(model.Refreshes);
        Assert.False(view.Has("#Decide"));
        Assert.Equal("No answer", view.TextOf("#WithdrawalState"));

        await AgeAsync(TimeSpan.FromMinutes(6));
        (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.True(model.CanSayHappened && model.CanSayNotHappened);
        // How much left is asked only of a request a day old.
        Assert.False(model.CanTakeBack || model.CanSayFailedAtExchange || model.CanSayLeft || model.Refreshes);
        Assert.StartsWith("OKX did not answer a withdrawal of 25 USDT at ", model.Sentence);
        Assert.EndsWith("Nothing else is sent on this account until you say whether it happened.", model.Sentence);
        Assert.Contains("Open the withdrawal history of OKX and look for 25 USDT at about ", view.TextOf("#HappenedForm"));
        Assert.Contains("Take the id from the entry at OKX that shows exactly these.", view.TextOf("#HappenedForm"));
        Assert.Contains(string.Format(PayoutWithdrawals.DidNotHappenWarningText, "OKX"), view.TextOf("#WentNowhere"));
        Assert.True(view.Has("#DidNotHappenForm"));
        // The decision stands under the red box, not in it: a red button on the box's red cannot be seen.
        Assert.True(view.Has("#WentNowhereDecisions #DidNotHappen"));
        Assert.False(view.Has("#WentNowhere #DidNotHappen"));
        Assert.False(view.Has("#FailedAtExchangeForm") || view.Has("#TakeBackForm") || view.Has("#LeftForm"));
        Assert.Equal(model.Seen.ToString(CultureInfo.InvariantCulture), view.Attribute("#DidNotHappenForm input[name=seen]", "value"));
        Assert.Empty(view.DeadEnds);

        // The list and the Settlement page say that it needs a person.
        var (list, listView) = await ListPageAsync(setup);
        Assert.Equal(row.Id, Assert.Single(list.NeedsYou).Id);
        Assert.False(list.Refreshes);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}", listView.Attribute("#NeedsYou a", "href"));
        Assert.Empty(listView.DeadEnds);
    }

    [Fact]
    public async Task Did_not_happen_through_the_page_asks_for_the_look_at_the_balance_and_then_settles()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);

        // A page that is older than the row is refused.
        var stale = PayoutPage(setup);
        Pages.Redirect(await stale.DidNotHappen(row.Id, page.Seen - 1, false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(PayoutWithdrawals.RowChangedText, Pages.StatusText(stale));

        // The balance is lower than before the request: the second form, with both balances and the box.
        setup.Money.SetBalance("USDT", 974m);
        var controller = PayoutPage(setup);
        var result = await controller.DidNotHappen(row.Id, page.Seen, false, null);
        var (asked, view) = await WithdrawalPageAsync(setup, row.Id, result, controller);
        Assert.True(asked.FollowUp is { NeedsBalanceBox: true, FailedAtExchange: false });
        Assert.Equal((1000m, 974m), (asked.FollowUp!.BalanceBefore, asked.FollowUp.BalanceNow));
        Assert.Contains("Before the request: 1000. Now: 974.", view.TextOf("#BalanceBox"));
        Assert.Contains("I have looked at the withdrawal history of OKX. This request is not there. The balance is lower for another reason.", view.TextOf("#BalanceBox"));
        // A lower balance says enough: what was credited since is neither counted nor shown.
        Assert.False(view.Has("#CreditedSince"));
        Assert.False(view.Has("#DepositsUncounted"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}/not-happened", view.Attribute("#BalanceBox form", "action"));
        Assert.True(view.Has("#WithdrawalErrors li"));
        Assert.Null(view.Section("PageHeadContent") is { } head && head.Contains("refresh") ? head : null);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var ticked = PayoutPage(setup);
        Pages.Redirect(await ticked.DidNotHappen(row.Id, asked.FollowUp.Seen, true, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as not sent.", Pages.StatusText(ticked));
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        var decision = (await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.DidNotHappenAction);
        Assert.Equal(Pages.UserId, decision.UserId);

        var (after, afterView) = await WithdrawalPageAsync(setup, row.Id);
        Assert.False(after.HasDecision);
        Assert.Equal("Not sent", afterView.TextOf("#WithdrawalState"));
        Assert.Contains("The withdrawal did not happen, payer@example.com", afterView.TextOf("#Decisions"));
        Assert.Equal("Awaiting payment again", FactOf(afterView, "#WithdrawalFacts", "In BTCPay"));
    }

    [Fact]
    public async Task Happened_through_the_page_takes_the_exchanges_id_or_the_persons_word()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);

        var empty = PayoutPage(setup);
        Pages.Redirect(await empty.Happened(row.Id, page.Seen, " ", false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(DecisionText.NoIdText, Pages.StatusText(empty));

        // The exchange cannot show the withdrawal by its id: the second form takes the person's word.
        var controller = PayoutPage(setup);
        var result = await controller.Happened(row.Id, page.Seen, " wd-777 ", false, null);
        var (asked, view) = await WithdrawalPageAsync(setup, row.Id, result, controller);
        Assert.True(asked.FollowUp is { NeedsWord: true, ExternalId: "wd-777" });
        Assert.Equal("wd-777", view.Attribute("#ByWord input[name=externalId]", "value"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}/happened-by-word", view.Attribute("#ByWord form", "action"));
        Assert.Contains(UIExchangePayPayoutsController.NeedsWordText, view.TextOf("#WithdrawalErrors"));
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var word = PayoutPage(setup);
        Pages.Redirect(await word.HappenedByWord(row.Id, asked.FollowUp!.Seen, asked.FollowUp.ExternalId, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as sent, on your word.", Pages.StatusText(word));
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "wd-777"), (row.State, row.ExternalId));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);

        var (after, afterView) = await WithdrawalPageAsync(setup, row.Id);
        Assert.False(after.HasDecision || after.Refreshes);
        Assert.Equal("Sent", afterView.TextOf("#WithdrawalState"));
        Assert.Equal("26 USDT", FactOf(afterView, "#WithdrawalFacts", "Left the account"));
        Assert.Contains("The withdrawal happened, payer@example.com", afterView.TextOf("#Decisions"));
    }

    [Fact]
    public async Task Happened_through_the_page_settles_as_the_exchange_shows_the_id()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);

        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.Happened(row.Id, page.Seen, own, false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as the exchange shows it.", Pages.StatusText(controller));
        Assert.Equal(own, (await RowAsync(row.Id)).ExternalId);
        Assert.NotEqual(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
    }

    [Fact]
    public async Task The_amount_that_left_is_given_on_the_page_and_a_part_stays_listed_until_it_is_noted()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        // Accepted and listed: nothing for a person, and the page loads itself again.
        var (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.False(model.HasDecision);
        Assert.True(model.Refreshes);
        Assert.Equal("Accepted by the exchange", view.TextOf("#WithdrawalState"));
        Assert.Contains("The exchange's id", view.TextOf("#Request"));

        await AgeAsync(TimeSpan.FromHours(25));
        (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.True(model.CanSayLeft && model.CanSayHappened && model.CanSayFailedAtExchange);
        Assert.False(model.CanSayNotHappened || model.CanTakeBack);
        Assert.True(view.Has("#LeftForm") && view.Has("#HappenedForm") && view.Has("#FailedAtExchangeForm"));
        Assert.False(view.Has("#DidNotHappenForm") || view.Has("#TakeBackForm"));
        Assert.Contains("0 up to 26 USDT.", view.TextOf("#LeftForm"));
        Assert.Equal("Still pending at the exchange.", model.Sentence);
        Assert.Equal(row.Id, Assert.Single((await ListPageAsync(setup)).Model.NeedsYou).Id);

        var unreadable = PayoutPage(setup);
        Pages.Redirect(await unreadable.Left(row.Id, model.Seen, "ten", false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("Enter how much left the account, with a point for decimals.", Pages.StatusText(unreadable));
        var tooMuch = PayoutPage(setup);
        Pages.Redirect(await tooMuch.Left(row.Id, model.Seen, "26.01", false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("Give how much left the account, the fee included: zero up to 26.", Pages.StatusText(tooMuch));
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(row.Id)).State);

        // Nothing left: that is "failed at the exchange", with its look at the balance.
        var zero = PayoutPage(setup);
        var asked = await WithdrawalPageAsync(setup, row.Id, await zero.Left(row.Id, model.Seen, "0", false, null), zero);
        Assert.True(asked.Model.FollowUp is { NeedsBalanceBox: true, FailedAtExchange: true });
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}/failed-at-exchange", asked.View.Attribute("#BalanceBox form", "action"));

        var part = PayoutPage(setup);
        Pages.Redirect(await part.Left(row.Id, model.Seen, "10", false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled with the amount you gave.", Pages.StatusText(part));
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.True(PayoutWithdrawals.PartSent(row));

        // The part is a difference nothing repairs: on the page, on the list and on Settlement until it is noted.
        (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.True(model.CanNote);
        Assert.False(model.HasDecision);
        Assert.Contains("OKX sent only a part of this payout: 10 of 25 USDT.", model.Sentence + model.Difference);
        Assert.True(view.Has("#Noted"));
        Assert.Null(model.Left);
        Assert.Equal(row.Id, Assert.Single((await ListPageAsync(setup)).Model.NeedsYou).Id);

        var noted = PayoutPage(setup);
        Pages.Redirect(await noted.Noted(row.Id, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("Noted.", Pages.StatusText(noted));
        (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.False(model.CanNote);
        Assert.False(view.Has("#Noted"));
        Assert.Empty((await ListPageAsync(setup)).Model.NeedsYou);
        var again = PayoutPage(setup);
        Pages.Redirect(await again.Noted(row.Id, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(PayoutWithdrawals.NothingToNoteText, Pages.StatusText(again));
    }

    [Fact]
    public async Task Failed_at_the_exchange_is_offered_for_a_withdrawal_the_exchange_no_longer_lists()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        setup.Money.Change(row.ClientId, r => r.NeverListed = true);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(61));

        var (model, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.True(model.CanSayFailedAtExchange);
        Assert.False(model.CanSayNotHappened);
        Assert.StartsWith("OKX accepted a withdrawal of 25 USDT at ", model.Sentence);
        Assert.EndsWith("and no longer lists it.", model.Sentence);
        Assert.True(view.Has("#FailedAtExchangeForm"));
        Assert.False(view.Has("#DidNotHappenForm"));
        Assert.Contains(string.Format(PayoutWithdrawals.DidNotHappenWarningText, "OKX"), view.TextOf("#WentNowhere"));
        Assert.True(view.Has("#WentNowhereDecisions #FailedAtExchange"));
        Assert.False(view.Has("#WentNowhere #FailedAtExchange"));

        // The funds are back: no box is asked for.
        setup.Money.SetBalance("USDT", 1000m);
        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.FailedAtExchange(row.Id, model.Seen, false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as failed at the exchange. Nothing left the account for it.", Pages.StatusText(controller));
        Assert.Equal(PayoutWithdrawalState.Failed, (await RowAsync(row.Id)).State);
        Assert.Contains("The withdrawal failed at the exchange, payer@example.com", (await WithdrawalPageAsync(setup, row.Id)).View.TextOf("#Decisions"));
    }

    // ---- The way to the transaction -------------------------------------------------------------------

    [Fact]
    public async Task A_withdrawal_that_was_sent_links_to_its_transaction_in_the_block_explorer_of_its_network()
    {
        const string txId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";
        const string link = "a.exchangepay-tx-link";
        var setup = await SetupAsync();
        async Task<string> SentAsync(string payoutId, string id)
        {
            var started = await StartAsync(setup, payoutId, 25m);
            await PassAsync(setup);
            setup.Money.Change((await RowAsync(started.RowId!)).ClientId,
                r => { r.WithdrawalState = global::ExchangePay.Core.WithdrawalState.Completed; r.TxId = id; r.Fee = 1m; });
            await AgeAsync(TimeSpan.FromMinutes(1));
            await PassAsync(setup);
            Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(started.RowId!)).State);
            return started.RowId!;
        }
        var onChain = await SentAsync("p1", txId);
        // An exchange also writes ids there that no block explorer knows.
        var words = await SentAsync("p2", "0xabc");

        var (model, view) = await WithdrawalPageAsync(setup, onChain);
        Assert.Equal(("Tron (TRC20)", txId, "https://tronscan.org/#/transaction/" + txId), (model.Network, model.TxId, model.TxLink));
        var shown = Assert.Single(view.Parts(link));
        Assert.Equal(("https://tronscan.org/#/transaction/" + txId, "_blank", "noreferrer noopener", "Open in the block explorer"),
            (shown.Attribute("href"), shown.Attribute("target"), shown.Attribute("rel"), shown.Text));
        Assert.Empty(view.DeadEnds);

        (model, view) = await WithdrawalPageAsync(setup, words);
        Assert.Equal(("0xabc", null), (model.TxId, model.TxLink));
        Assert.False(view.Has(link));
        Assert.Contains("0xabc", view.Text);

        // The store's owner names the network and gives it another explorer: the page follows.
        Assert.Empty(await setup.Host.Settings.ChangeNamesAsync(Store, n =>
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}" }));

        (model, view) = await WithdrawalPageAsync(setup, onChain);
        Assert.Equal(("My Tron", "https://explorer.example/tx/" + txId), (model.Network, model.TxLink));
        Assert.Equal("https://explorer.example/tx/" + txId, view.Attribute(link, "href"));
        Assert.DoesNotContain("tronscan", view.Html);
        Assert.Null((await WithdrawalPageAsync(setup, words)).Model.TxLink);
    }

    // ---- The list, the Settlement page and who may see what -------------------------------------------

    [Fact]
    public async Task The_list_shows_what_is_on_its_way_and_what_ended_and_is_empty_for_a_store_without_payouts()
    {
        var setup = await SetupAsync();

        var (model, view) = await ListPageAsync(setup);
        Assert.False(model.Any || model.Refreshes);
        Assert.True(view.Has("#NoWithdrawals"));
        Assert.False(view.Has("#PayoutsOpen") || view.Has("#PayoutsEnded") || view.Has("#NeedsYou"));
        Assert.DoesNotContain("refresh", view.Section("PageHeadContent") ?? "");

        var done = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        setup.Money.Change((await RowAsync(done.RowId!)).ClientId, r => { r.WithdrawalState = global::ExchangePay.Core.WithdrawalState.Completed; r.TxId = "0xabc"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);
        var waiting = await StartAsync(setup, "p2", 30m);
        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(done.RowId!)).State);

        (model, view) = await ListPageAsync(setup);
        Assert.Equal(waiting.RowId, Assert.Single(model.Open).Id);
        Assert.Equal(done.RowId, Assert.Single(model.Ended).Id);
        Assert.Empty(model.NeedsYou);
        Assert.True(model.Refreshes);
        Assert.Contains("http-equiv=\"refresh\"", view.Section("PageHeadContent"));
        Assert.Equal("Waits to be sent", view.TextOf("#PayoutsOpen .badge"));
        Assert.Equal("Sent", view.TextOf("#PayoutsEnded .badge"));
        Assert.Contains("Sent 25 USDT.", view.TextOf("#PayoutsEnded"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{waiting.RowId}", view.Attribute("#PayoutsOpen a", "href"));
        Assert.False(view.Has("#NoWithdrawals"));
        Assert.Empty(view.DeadEnds);
    }

    // ---- The list: a page at a time, narrowed, and bounded ---------------------------------------------

    private static readonly string[] ListNames = ["state", "asset", "payout", "from", "to", "tz", "show", "skip", "count"];

    private static string ListPath => $"/plugins/{Store}/exchangepay/payouts/withdrawals";

    private static DateTimeOffset Day(int day, int hour = 0, int minute = 0) => new(2026, 1, day, hour, minute, 0, TimeSpan.Zero);

    private static async Task<(PayoutWithdrawalsViewModel Model, RenderedView View)> ListAsync(Setup setup, string? state = null, string? asset = null,
        string? payout = null, string? from = null, string? to = null, string? tz = null, string? show = null, int skip = 0, int count = 0)
    {
        var controller = PayoutPage(setup);
        var result = await controller.Withdrawals(state, asset, payout, from, to, tz, show, skip, count);
        return (Pages.Model<PayoutWithdrawalsViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Withdrawals), result));
    }

    /// <summary>
    /// Opens what an address the page printed leads to. It has to lead to the named part of this page, and
    /// every name in it has to be one the page reads: a filter under another name would be dropped unseen.
    /// </summary>
    private static Task<(PayoutWithdrawalsViewModel Model, RenderedView View)> OpenAsync(Setup setup, ListAddresses.Address address,
        string part = PayoutPages.EndedFragment)
    {
        Assert.Equal(ListPath, address.Path);
        Assert.Equal(part, address.Fragment);
        Assert.All(address.Query.Keys, name => Assert.Contains(name, ListNames));
        return ListAsync(setup, address.Text("state"), address.Text("asset"), address.Text("payout"), address.Text("from"), address.Text("to"),
            address.Text("tz"), address.Text("show"), address.Number("skip"), address.Number("count"));
    }

    private static Task<(PayoutWithdrawalsViewModel Model, RenderedView View)> PressAsync(Setup setup, RenderedView view, string link,
        string part = PayoutPages.EndedFragment) =>
        OpenAsync(setup, ListAddresses.Of(view.Attribute(link, "href")), part);

    private static string[] Ids(IEnumerable<PayoutWithdrawalRowViewModel> rows) => rows.Select(r => r.Id).ToArray();

    /// <summary>
    /// Withdrawals written as rows, the way years of paying out leave them: number i was sent and ended i
    /// minutes after <paramref name="first"/>, so the one with the highest number is the newest.
    /// </summary>
    private async Task<List<PayoutWithdrawalData>> WithdrawalsAsync(Setup setup, int count, DateTimeOffset first, Action<int, PayoutWithdrawalData>? change = null,
        string name = "made", string store = Store)
    {
        var rows = new List<PayoutWithdrawalData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var at = first.AddMinutes(i);
            var row = new PayoutWithdrawalData
            {
                Id = $"{name}-{i:D5}", PayoutId = $"payout-{name}-{i:D5}", StoreId = store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey,
                HoldKey = setup.Account.AccountKey, Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = TronAddress, PayoutAmount = i,
                RequestAmount = i, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = $"client-{name}-{i:D5}",
                State = PayoutWithdrawalState.Completed, SyncedState = PayoutWithdrawals.CompletedMark, ExternalId = $"ext-{name}-{i}", TxId = $"0x{name}{i}",
                Fee = 1m, RequestedAt = at.AddSeconds(-40), AnsweredAt = at.AddSeconds(-30), StartedBy = User, CreatedAt = at.AddMinutes(-1), UpdatedAt = at,
                FinishedAt = at
            };
            change?.Invoke(i, row);
            db.PayoutWithdrawals.Add(row);
            rows.Add(row);
        }
        await db.SaveChangesAsync();
        return rows;
    }

    /// <summary>Makes a row one that was written and not sent yet: it has not ended and waits for nobody.</summary>
    private static void NotEnded(PayoutWithdrawalData row)
    {
        row.State = PayoutWithdrawalState.Queued;
        row.SyncedState = PayoutWithdrawals.InProgressMark;
        (row.ExternalId, row.TxId, row.Fee, row.RequestedAt, row.AnsweredAt, row.FinishedAt) = (null, null, null, null, null, null);
    }

    [Fact]
    public async Task The_ended_withdrawals_come_a_page_at_a_time_the_newest_first_and_the_pager_leads_through_all_of_them_and_back()
    {
        var setup = await SetupAsync();
        var rows = await WithdrawalsAsync(setup, 120, Day(10));
        string[] Newest(int skip, int take) => rows.AsEnumerable().Reverse().Skip(skip).Take(take).Select(r => r.Id).ToArray();

        var (model, view) = await ListAsync(setup);
        Assert.Equal(Newest(0, 50), Ids(model.Ended));
        Assert.Equal(50, view.Count("#PayoutsEnded tbody tr"));
        Assert.Equal((0, 50, 50, 120, false, true), (model.Pager!.Skip, model.Pager.Count, model.Pager.Shown, model.Pager.Total, model.Pager.TotalIsMore, model.Pager.HasNext));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#EndedRange"));
        Assert.False(view.Has("#EndedPrev"));
        Assert.Equal($"{ListPath}?skip=50#Ended", view.Attribute("#EndedNext", "href"));
        Assert.Equal(["50", "100"], view.TextsOf("#EndedSizes a"));
        Assert.Equal("50", view.TextOf("#EndedSizes .active"));
        // An ended withdrawal shows when it ended, and the page has its one switch between dates and "how long ago".
        Assert.StartsWith("Started", view.TextsOf("#PayoutsEnded thead th")[0]);
        Assert.Equal(["Ended", "Account", "State", "What it says"], view.TextsOf("#PayoutsEnded thead th").Skip(1));
        Assert.Equal(1, view.Count("#PayoutsEnded thead .switch-time-format"));
        Assert.Equal(1, view.Count(".switch-time-format"));
        Assert.False(model.Refreshes);
        Assert.Null(ListAddresses.Refresh(view));
        Assert.Empty(view.DeadEnds);

        // Forwards to the last page...
        (model, view) = await PressAsync(setup, view, "#EndedNext");
        Assert.Equal(Newest(50, 50), Ids(model.Ended));
        Assert.Equal("51 – 100, Total: 120", view.TextOf("#EndedRange"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup, view, "#EndedNext");
        Assert.Equal(Newest(100, 20), Ids(model.Ended));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#EndedRange"));
        Assert.False(model.Pager!.HasNext);
        Assert.False(view.Has("#EndedNext"));
        Assert.Empty(view.DeadEnds);

        // ...and back to the first, whose address names no page at all.
        (model, view) = await PressAsync(setup, view, "#EndedPrev");
        Assert.Equal(Newest(50, 50), Ids(model.Ended));
        Assert.Equal($"{ListPath}#Ended", view.Attribute("#EndedPrev", "href"));
        (model, view) = await PressAsync(setup, view, "#EndedPrev");
        Assert.Equal(Newest(0, 50), Ids(model.Ended));
        Assert.False(view.Has("#EndedPrev"));
    }

    [Fact]
    public async Task A_page_of_the_ended_withdrawals_has_the_size_the_reader_chose_and_a_page_beyond_the_last_one_leads_back()
    {
        var setup = await SetupAsync();
        var rows = await WithdrawalsAsync(setup, 120, Day(10));
        string[] Newest(int skip, int take) => rows.AsEnumerable().Reverse().Skip(skip).Take(take).Select(r => r.Id).ToArray();

        var (_, first) = await ListAsync(setup);
        var hundred = first.Parts("#EndedSizes a").Single(a => a.Text == "100");
        Assert.Equal($"{ListPath}?count=100#Ended", hundred.Attribute("href"));
        var (model, view) = await OpenAsync(setup, ListAddresses.Of(hundred.Attribute("href")));
        Assert.Equal(Newest(0, 100), Ids(model.Ended));
        Assert.Equal("1 – 100, Total: 120", view.TextOf("#EndedRange"));
        Assert.Equal("100", view.TextOf("#EndedSizes .active"));
        // The size goes along to the next page, back from it, and into the form of the filters.
        Assert.Equal($"{ListPath}?skip=100&count=100#Ended", view.Attribute("#EndedNext", "href"));
        Assert.Equal("100", view.Attribute("#PayoutsFilter input[name=count]", "value"));
        (model, view) = await PressAsync(setup, view, "#EndedNext");
        Assert.Equal(Newest(100, 20), Ids(model.Ended));
        Assert.Equal($"{ListPath}?count=100#Ended", view.Attribute("#EndedPrev", "href"));
        Assert.Empty(view.DeadEnds);

        (model, view) = await ListAsync(setup, count: 250);
        Assert.Equal(Newest(0, 120), Ids(model.Ended));
        Assert.Equal("1 – 120, Total: 120", view.TextOf("#EndedRange"));
        Assert.Equal(["50", "100", "250"], view.TextsOf("#EndedSizes a"));
        Assert.False(view.Has("#EndedNext") || view.Has("#EndedPrev"));

        // A size the list does not offer is the usual one, and a start before the list is its start.
        foreach (var size in new[] { 7, -1, 51, 100_000 })
        {
            (model, _) = await ListAsync(setup, count: size);
            Assert.Equal((50, 50), (model.Pager!.Count, model.Ended.Count));
        }
        (model, view) = await ListAsync(setup, skip: -30);
        Assert.Equal(Newest(0, 50), Ids(model.Ended));
        Assert.False(view.Has("#EndedPrev"));

        // A page beyond the last withdrawal says so, with the length of the list, and leads back.
        foreach (var skip in new[] { 150, 5000, int.MaxValue })
        {
            (model, view) = await ListAsync(setup, skip: skip);
            Assert.Empty(model.Ended);
            Assert.True(model.Pager!.BeyondEnd);
            Assert.False(view.Has("#PayoutsEnded") || view.Has("#PayoutsEmpty") || view.Has("#NoWithdrawals"));
            Assert.Contains("There is no withdrawal this far back.", view.TextOf("#PayoutsBeyond"));
            Assert.Equal("Total: 120", view.TextOf("#EndedRange"));
            Assert.Empty(view.DeadEnds);
        }
        (model, view) = await PressAsync(setup, view, "#PayoutsBeyond a");
        Assert.Equal(Newest(0, 50), Ids(model.Ended));
    }

    /// <summary>
    /// Seven ended withdrawals on three days, in two assets and every end state, the newest being w7; two
    /// of them (w2 and w4) were tries of the payout "payout-twice", whose third try (o2) is on its way; o1
    /// is another payout's withdrawal that waits to be sent.
    /// </summary>
    private async Task MixedWithdrawalsAsync(Setup setup)
    {
        (PayoutWithdrawalState State, string Asset, DateTimeOffset At)[] made =
        [
            (PayoutWithdrawalState.Completed, "USDT", Day(10, 10)),
            (PayoutWithdrawalState.Failed, "USDT", Day(10, 23, 30)),
            (PayoutWithdrawalState.Refused, "USDC", Day(11, 0, 30)),
            (PayoutWithdrawalState.NotSent, "USDT", Day(11, 12)),
            (PayoutWithdrawalState.TakenBack, "USDC", Day(12, 9)),
            (PayoutWithdrawalState.Duplicate, "USDT", Day(12, 20)),
            (PayoutWithdrawalState.Completed, "USDC", Day(12, 21))
        ];
        await WithdrawalsAsync(setup, made.Length, Day(1), (i, row) =>
        {
            var (state, asset, at) = made[i - 1];
            (row.Id, row.State, row.Asset) = ($"w{i}", state, asset);
            row.CreatedAt = at.AddMinutes(-5);
            row.UpdatedAt = at;
            row.FinishedAt = at;
            // Somebody has looked at the duplicate: it waits for nobody.
            row.NotedAt = state == PayoutWithdrawalState.Duplicate ? at : null;
            if (i is 2 or 4)
                row.PayoutId = "payout-twice";
        });
        await WithdrawalsAsync(setup, 2, Day(13), (i, row) =>
        {
            NotEnded(row);
            row.Id = $"o{i}";
            if (i == 2)
                row.PayoutId = "payout-twice";
        }, name: "open");
    }

    [Fact]
    public async Task Each_filter_narrows_the_ended_withdrawals_alone_and_together_and_the_ones_on_their_way_stay_listed()
    {
        var setup = await SetupAsync();
        await MixedWithdrawalsAsync(setup);
        async Task<string[]> ShownAsync(string? state = null, string? asset = null, string? payout = null, string? from = null, string? to = null,
            string? tz = null)
        {
            var (model, view) = await ListAsync(setup, state, asset, payout, from, to, tz);
            Assert.Equal(model.Ended.Count, model.Pager!.Total);
            Assert.Equal(model.Ended.Count, view.Has("#PayoutsEnded") ? view.Count("#PayoutsEnded tbody tr") : 0);
            // What has not ended is listed above whatever the ended ones are narrowed to.
            Assert.Equal(["o1", "o2"], Ids(model.Open));
            Assert.Equal(2, view.Count("#PayoutsOpen tbody tr"));
            Assert.Equal(["USDC", "USDT"], model.Filter.Assets);
            Assert.Empty(view.DeadEnds);
            return Ids(model.Ended);
        }

        Assert.Equal(["w7", "w6", "w5", "w4", "w3", "w2", "w1"], await ShownAsync());
        // The state it ended in.
        Assert.Equal(["w7", "w1"], await ShownAsync(state: "Completed"));
        Assert.Equal(["w2"], await ShownAsync(state: "Failed"));
        Assert.Equal(["w3"], await ShownAsync(state: "Refused"));
        Assert.Equal(["w4"], await ShownAsync(state: "NotSent"));
        Assert.Equal(["w5"], await ShownAsync(state: "TakenBack"));
        Assert.Equal(["w6"], await ShownAsync(state: "Duplicate"));
        // The asset, one of those the store ever paid out.
        Assert.Equal(["w7", "w5", "w3"], await ShownAsync(asset: "USDC"));
        Assert.Equal(["w6", "w4", "w2", "w1"], await ShownAsync(asset: "USDT"));
        // The days it ended on, which are days of the reader's time zone and of UTC when the browser named none.
        Assert.Equal(["w7", "w6", "w5", "w4", "w3"], await ShownAsync(from: "2026-01-11"));
        Assert.Equal(["w4", "w3", "w2", "w1"], await ShownAsync(to: "2026-01-11"));
        Assert.Equal(["w4", "w3"], await ShownAsync(from: "2026-01-11", to: "2026-01-11"));
        Assert.Equal(["w4", "w3", "w2"], await ShownAsync(from: "2026-01-11", to: "2026-01-11", tz: "Asia/Tokyo"));
        Assert.Equal(["w4"], await ShownAsync(from: "2026-01-11", to: "2026-01-11", tz: "America/New_York"));
        Assert.Equal(["w4", "w3"], await ShownAsync(from: "2026-01-11", to: "2026-01-11", tz: "Mars/Olympus_Mons"));
        // The payout, by its id exactly as it is: every withdrawal of it, the one that has not ended first.
        Assert.Equal(["o2", "w4", "w2"], await ShownAsync(payout: "payout-twice"));
        Assert.Equal(["o2", "w4", "w2"], await ShownAsync(payout: "  payout-twice "));
        Assert.Equal(["o1"], await ShownAsync(payout: "payout-open-00001"));
        Assert.Equal(["w7"], await ShownAsync(payout: "payout-made-00007"));
        Assert.Empty(await ShownAsync(payout: "payout-twic"));
        Assert.Empty(await ShownAsync(payout: "PAYOUT-TWICE"));
        Assert.Empty(await ShownAsync(payout: "payout-%"));
        // Together.
        Assert.Equal(["w7"], await ShownAsync(state: "Completed", asset: "USDC"));
        Assert.Equal(["w7"], await ShownAsync(state: "Completed", asset: "USDC", from: "2026-01-12", to: "2026-01-12"));
        Assert.Equal(["w2"], await ShownAsync(state: "Failed", asset: "USDT", to: "2026-01-10"));
        Assert.Equal(["w2"], await ShownAsync(state: "Failed", payout: "payout-twice"));
        Assert.Equal(["w4"], await ShownAsync(payout: "payout-twice", from: "2026-01-11"));
        Assert.Equal(["w5", "w3"], await ShownAsync(asset: "USDC", to: "2026-01-12", tz: "Asia/Tokyo"));
        Assert.Empty(await ShownAsync(state: "Refused", asset: "USDT"));
        Assert.Empty(await ShownAsync(payout: "payout-twice", asset: "USDC"));

        // The page says what it is showing when it shows one payout, and names the zone of its days.
        var (_, one) = await ListAsync(setup, payout: "payout-twice", from: "2026-01-01", tz: "Asia/Tokyo");
        Assert.Equal("Withdrawals of this payout", one.TextOf("#Ended h5"));
        Assert.Equal("payout-twice", one.Attribute("#PayoutsPayout", "value"));
        Assert.Equal(["Asia/Tokyo", "Asia/Tokyo"], one.TextsOf("#PayoutsFilter label span[timezone]"));
        Assert.Equal("Asia/Tokyo", one.Attribute("#PayoutsZone", "value"));
        var (_, every) = await ListAsync(setup);
        Assert.Equal("Ended", every.TextOf("#Ended h5"));
        Assert.Equal(["", ""], every.TextsOf("#PayoutsFilter label span[timezone]"));
        Assert.Equal("", every.Attribute("#PayoutsZone", "value"));
        Assert.NotNull(every.Attribute("#PayoutsZone", "timezone"));
        Assert.Equal(["Every asset", "USDC", "USDT"], every.TextsOf("#PayoutsAsset option"));
        Assert.Equal(["Every state", "Sent", "Failed", "Refused by the exchange", "Not sent", "Taken back", "Sent a second time"], every.TextsOf("#PayoutsState option"));
    }

    [Fact]
    public async Task The_links_and_the_form_of_the_ended_withdrawals_carry_the_filters_and_a_changed_filter_starts_at_the_first_page()
    {
        var setup = await SetupAsync();
        // 130 withdrawals, one a minute from 00:01 on the 10th; every third one failed, the others were sent.
        var rows = await WithdrawalsAsync(setup, 130, Day(10), (i, row) => row.State = i % 3 == 0 ? PayoutWithdrawalState.Failed : PayoutWithdrawalState.Completed);
        var sent = rows.Where(r => r.State == PayoutWithdrawalState.Completed).Select(r => r.Id).Reverse().ToArray();
        Assert.Equal(87, sent.Length);

        var (model, view) = await ListAsync(setup, state: "Completed", asset: "USDT", from: "2026-01-10", to: "2026-01-10", tz: "Europe/Istanbul");
        Assert.Equal(sent.Take(50), Ids(model.Ended));
        Assert.Equal("1 – 50, Total: 87", view.TextOf("#EndedRange"));
        var next = ListAddresses.Of(view.Attribute("#EndedNext", "href"));
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["state"] = "Completed", ["asset"] = "USDT", ["from"] = "2026-01-10", ["to"] = "2026-01-10", ["tz"] = "Europe/Istanbul", ["skip"] = "50"
            },
            next.Query);

        (model, view) = await OpenAsync(setup, next);
        Assert.Equal(sent.Skip(50), Ids(model.Ended));
        Assert.Equal("51 – 87, Total: 87", view.TextOf("#EndedRange"));
        var prev = ListAddresses.Of(view.Attribute("#EndedPrev", "href"));
        Assert.Equal(next.Query.Where(pair => pair.Key != "skip").OrderBy(pair => pair.Key), prev.Query.OrderBy(pair => pair.Key));
        Assert.All(view.Parts("#EndedSizes a"), size =>
        {
            var address = ListAddresses.Of(size.Attribute("href"));
            Assert.Equal(("Completed", "USDT", "Europe/Istanbul", 50), (address.Text("state"), address.Text("asset"), address.Text("tz"), address.Number("skip")));
        });

        // The form shows what the list is narrowed to; sent as it is, it asks for the same list from its
        // first page, because it has no field for the page.
        var form = view.Part("#PayoutsFilter");
        Assert.Equal("Sent", form.TextOf("#PayoutsState option[selected]"));
        Assert.Equal("USDT", form.TextOf("#PayoutsAsset option[selected]"));
        Assert.Equal(("2026-01-10", "2026-01-10"), (form.Attribute("#PayoutsFrom", "value"), form.Attribute("#PayoutsTo", "value")));
        var same = ListAddresses.Sent(form);
        Assert.Equal(prev.Query.Append(new("payout", "")).OrderBy(pair => pair.Key), same.Query.OrderBy(pair => pair.Key));
        Assert.Equal(PayoutPages.EndedFragment, same.Fragment);
        // Sent with another state, it shows that state's first page and keeps every other filter.
        (model, view) = await OpenAsync(setup, ListAddresses.Sent(form, ("state", "Failed")));
        Assert.Equal(0, model.Pager!.Skip);
        Assert.Equal(rows.Where(r => r.State == PayoutWithdrawalState.Failed).Select(r => r.Id).Reverse(), Ids(model.Ended));
        Assert.Equal("Failed", view.TextOf("#PayoutsState option[selected]"));
        Assert.Equal("USDT", view.TextOf("#PayoutsAsset option[selected]"));
        // Sent with a payout's id, it shows that payout's withdrawal if the other filters let it through.
        (model, view) = await OpenAsync(setup, ListAddresses.Sent(form, ("payout", "payout-made-00001")));
        Assert.Equal(["made-00001"], Ids(model.Ended));
        Assert.Empty(view.DeadEnds);

        // "Clear filters" drops them all and keeps the size of the page.
        (model, view) = await ListAsync(setup, state: "Failed", count: 100);
        Assert.Equal($"{ListPath}?count=100#Ended", view.Attribute("#PayoutsClear", "href"));
        (model, view) = await PressAsync(setup, view, "#PayoutsClear");
        Assert.False(model.Filter.Asked);
        Assert.Equal(100, model.Ended.Count);
        Assert.Equal("1 – 100, Total: 130", view.TextOf("#EndedRange"));
        Assert.False(view.Has("#PayoutsClear"));
        Assert.False(view.Has("#PayoutsFilter option[selected]"));
    }

    [Fact]
    public async Task What_the_address_of_the_list_asks_for_and_cannot_be_read_narrows_nothing_and_a_day_that_is_none_is_told_beside_its_field()
    {
        var setup = await SetupAsync();
        await MixedWithdrawalsAsync(setup);
        string[] all = ["w7", "w6", "w5", "w4", "w3", "w2", "w1"];

        // A state no withdrawal ends in or there is none of, an asset the store never paid out, a payout id
        // longer than any, a list there is none of, and whatever else an address can be made to say.
        foreach (var (state, asset, payout, show) in new (string?, string?, string?, string?)[]
                 {
                     ("Queued", null, null, null), ("Unknown", null, null, null), ("Sent", null, null, null), ("completed", null, null, null),
                     ("5", null, null, null), ("Completed,Failed", null, null, null), ("<script>", null, null, null), (" ", null, null, null),
                     (null, "usdt", null, null), (null, "DOGE", null, null), (null, "' OR 1=1 --", null, null), (null, new string('A', 5000), null, null),
                     (null, null, new string('p', 129), null), (null, null, "   ", null), (null, null, "payout-twice\0", null),
                     (null, null, "payout\ud83d", null), ("Failed\0", "USDT\0", "\0", "open\0"),
                     (null, null, null, "everything"), (null, null, null, "Open"), (null, null, null, ""),
                     ("", "", "", "")
                 })
        {
            var (model, view) = await ListAsync(setup, state, asset, payout, show: show);
            Assert.Equal(all, Ids(model.Ended));
            Assert.False(model.Filter.Active || model.ShowsOpen);
            Assert.False(view.Has("#PayoutsFilter option[selected]"));
            Assert.DoesNotContain("<script>", view.Html);
            Assert.Empty(view.DeadEnds);
        }

        // A state is read by its name: the number it is kept under is not one.
        for (var number = -1; number <= 12; number++)
        {
            var (model, _) = await ListAsync(setup, state: number.ToString());
            Assert.Equal(all, Ids(model.Ended));
            Assert.False(model.Filter.Active);
        }

        // A payout id is looked for as it is written, whatever is written: it finds nothing, and breaks nothing.
        foreach (var payout in new[] { "' OR 1=1 --", "<script>alert(1)</script>", "%", "_", "\\", new string('p', 128), "payout twice" })
        {
            var (model, view) = await ListAsync(setup, payout: payout);
            Assert.Empty(model.Ended);
            Assert.True(view.Has("#PayoutsEmpty"));
            Assert.DoesNotContain("<script>", view.Html);
        }

        // A first day that is no day narrows nothing; the last day still does. The field keeps what was
        // typed and says what is wrong with it.
        var (wrong, page) = await ListAsync(setup, from: "yesterday", to: "2026-01-11", count: 100);
        Assert.Equal(["w4", "w3", "w2", "w1"], Ids(wrong.Ended));
        Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#PayoutsFromError"));
        Assert.Equal("yesterday", page.Attribute("#PayoutsFrom", "value"));
        Assert.Contains("is-invalid", page.Attribute("#PayoutsFrom", "class"));
        Assert.False(page.Has("#PayoutsToError"));
        // A link to another page does not carry what could not be read.
        Assert.Equal($"{ListPath}?to=2026-01-11#Ended", page.Parts("#EndedSizes a").First().Attribute("href"));
        Assert.True(page.Has("#PayoutsClear"));

        foreach (var day in new[] { "2026-02-30", "11.01.2026", "2026-1-11", "0000-00-00", new string('9', 400) })
        {
            (wrong, page) = await ListAsync(setup, from: day, to: day);
            Assert.Equal(all, Ids(wrong.Ended));
            Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#PayoutsFromError"));
            Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#PayoutsToError"));
            // Nothing narrows the list, and what was typed can still be cleared.
            Assert.True(page.Has("#PayoutsClear"));
        }
        (wrong, page) = await ListAsync(setup, from: "2026-01-11\0", to: "\0", tz: "Asia/Tokyo\0");
        Assert.Equal(all, Ids(wrong.Ended));
        Assert.Equal("UTC", wrong.Filter.Days.TimeZone);
        (wrong, page) = await ListAsync(setup, from: "2026-01-12", to: "2026-01-10");
        Assert.Equal(["w7", "w6", "w5"], Ids(wrong.Ended));
        Assert.Equal(DayRangeViewModel.BeforeFirstDayText, page.TextOf("#PayoutsToError"));
        Assert.False(page.Has("#PayoutsFromError"));
    }

    [Fact]
    public async Task Filters_that_no_ended_withdrawal_matches_say_so_and_offer_to_clear_them()
    {
        var setup = await SetupAsync();
        await MixedWithdrawalsAsync(setup);

        var (model, view) = await ListAsync(setup, state: "Refused", asset: "USDT", count: 100);
        Assert.Empty(model.Ended);
        Assert.Equal(0, model.Pager!.Total);
        Assert.True(model.Any);
        Assert.False(view.Has("#PayoutsEnded") || view.Has("#NoWithdrawals") || view.Has("#PayoutsBeyond"));
        Assert.Contains("No withdrawal matches these filters.", view.TextOf("#PayoutsEmpty"));
        // The form is still there with what was chosen, and what has not ended is still listed.
        Assert.Equal("Refused by the exchange", view.TextOf("#PayoutsState option[selected]"));
        Assert.Equal(2, view.Count("#PayoutsOpen tbody tr"));
        Assert.Equal($"{ListPath}?count=100#Ended", view.Attribute("#PayoutsEmpty a", "href"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup, view, "#PayoutsEmpty a");
        Assert.Equal(7, model.Ended.Count);
        Assert.False(view.Has("#PayoutsEmpty"));

        // The same on a later page of a narrowed list that has no withdrawal at all.
        (_, view) = await ListAsync(setup, state: "Refused", asset: "USDT", skip: 50);
        Assert.True(view.Has("#PayoutsEmpty"));
        Assert.False(view.Has("#PayoutsBeyond"));

        // A store whose withdrawals have all not ended yet shows them and no filter over nothing...
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"FinishedAt\" IS NOT NULL");
        (model, view) = await ListAsync(setup);
        Assert.True(model.Any);
        Assert.True(view.Has("#PayoutsOpen"));
        Assert.False(view.Has("#Ended") || view.Has("#PayoutsFilter") || view.Has("#NoWithdrawals"));
        // ...unless the address asks for something: a payout that is on its way is found by its id.
        (model, view) = await ListAsync(setup, payout: "payout-twice");
        Assert.Equal(["o2"], Ids(model.Ended));
        Assert.Equal("Waits to be sent", view.TextOf("#PayoutsEnded .badge"));
        Assert.Equal("", view.Parts("#PayoutsEnded tbody td")[1].Text);

        // A store without any withdrawal says that whatever the address asks for.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\"");
        foreach (var (state, show, skip) in new (string?, string?, int)[] { (null, null, 0), ("Failed", null, 0), (null, "open", 0), (null, null, 50) })
        {
            (model, view) = await ListAsync(setup, state: state, show: show, skip: skip);
            Assert.False(model.Any || model.Refreshes);
            Assert.True(view.Has("#NoWithdrawals"));
            Assert.False(view.Has("#Ended") || view.Has("#Open") || view.Has("#PayoutsFilter"));
            Assert.Empty(view.DeadEnds);
        }
    }

    [Fact]
    public async Task The_withdrawals_that_have_not_ended_are_shown_up_to_a_bound_and_the_rest_is_counted_and_paged_on_request()
    {
        var setup = await SetupAsync();
        // 130 withdrawals that wait to be sent, the oldest first in the list, and 3 that ended.
        var open = await WithdrawalsAsync(setup, 130, Day(10), (_, row) => NotEnded(row), name: "open");
        await WithdrawalsAsync(setup, 3, Day(9));
        var ids = open.Select(r => r.Id).ToArray();

        var (model, view) = await ListAsync(setup, state: "Completed");
        Assert.Equal(PayoutPages.OpenLength, model.Open.Count);
        Assert.Equal(ids.Take(100), Ids(model.Open));
        Assert.Equal(30, model.OpenMore);
        Assert.Equal(100, view.Count("#PayoutsOpen tbody tr"));
        Assert.StartsWith("30 more have not ended. These are the oldest.", view.TextOf("#PayoutsOpenMore"));
        Assert.Equal("Page through all of them", view.TextOf("#PayoutsOpenMore a"));
        Assert.Equal($"{ListPath}?show=open#Open", view.Attribute("#PayoutsOpenMore a", "href"));
        Assert.Equal(3, model.Ended.Count);
        Assert.False(model.ShowsOpen);
        Assert.Empty(view.DeadEnds);

        // All of them, a page at a time, the oldest first, with their exact number.
        (model, view) = await PressAsync(setup, view, "#PayoutsOpenMore a", PayoutPages.OpenFragment);
        Assert.True(model.ShowsOpen);
        Assert.Equal(ids.Take(50), Ids(model.Open));
        Assert.Empty(model.Ended);
        Assert.Equal("Not ended", view.TextOf("#Open h5"));
        Assert.Equal("1 – 50, Total: 130", view.TextOf("#OpenRange"));
        Assert.Equal($"{ListPath}?show=open&skip=50#Open", view.Attribute("#OpenNext", "href"));
        Assert.Equal(["50", "100"], view.TextsOf("#OpenSizes a"));
        Assert.Equal(["Account", "State", "What it says"], view.TextsOf("#PayoutsOpen thead th").Skip(1));
        Assert.Equal(1, view.Count(".switch-time-format"));
        Assert.False(view.Has("#Ended") || view.Has("#PayoutsFilter") || view.Has("#PayoutsOpenMore"));
        Assert.Equal(ListPath, view.Attribute("#PayoutsBackToEnded", "href"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup, view, "#OpenNext", PayoutPages.OpenFragment);
        Assert.Equal(ids.Skip(50).Take(50), Ids(model.Open));
        Assert.Equal("51 – 100, Total: 130", view.TextOf("#OpenRange"));
        (model, view) = await PressAsync(setup, view, "#OpenNext", PayoutPages.OpenFragment);
        Assert.Equal(ids.Skip(100), Ids(model.Open));
        Assert.Equal("101 – 130, Total: 130", view.TextOf("#OpenRange"));
        Assert.False(view.Has("#OpenNext"));
        Assert.Equal($"{ListPath}?show=open&skip=50#Open", view.Attribute("#OpenPrev", "href"));
        (model, view) = await PressAsync(setup, view, "#OpenPrev", PayoutPages.OpenFragment);
        Assert.Equal(ids.Skip(50).Take(50), Ids(model.Open));
        // In another size, from the same place.
        (model, view) = await OpenAsync(setup, ListAddresses.Of(view.Parts("#OpenSizes a").Single(a => a.Text == "100").Attribute("href")), PayoutPages.OpenFragment);
        Assert.Equal(ids.Skip(50).Take(80), Ids(model.Open));
        Assert.Equal("51 – 130, Total: 130", view.TextOf("#OpenRange"));

        // Beyond the last one the page says so and leads back; the way back to the ended ones is always there.
        (model, view) = await ListAsync(setup, show: "open", skip: 500);
        Assert.Empty(model.Open);
        Assert.Contains("There is no withdrawal this far back.", view.TextOf("#PayoutsOpenBeyond"));
        Assert.Equal("Total: 130", view.TextOf("#OpenRange"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup, view, "#PayoutsOpenBeyond a", PayoutPages.OpenFragment);
        Assert.Equal(ids.Take(50), Ids(model.Open));
        var (back, backView) = await OpenAsync(setup, ListAddresses.Of(view.Attribute("#PayoutsBackToEnded", "href")), part: "");
        Assert.False(back.ShowsOpen);
        Assert.Equal(3, back.Ended.Count);
        Assert.True(backView.Has("#PayoutsOpenMore"));

        // Exactly as many as the bound are all shown, and nothing more is offered.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" > 'open-00100' AND \"Id\" LIKE 'open-%'");
        (model, view) = await ListAsync(setup);
        Assert.Equal((100, 0), (model.Open.Count, model.OpenMore));
        Assert.False(view.Has("#PayoutsOpenMore"));

        // Once every withdrawal has ended the list of the ones that have not says so.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'open-%'");
        (model, view) = await ListAsync(setup, show: "open");
        Assert.Empty(model.Open);
        Assert.Equal("Every withdrawal has ended.", view.TextOf("#PayoutsOpenEmpty"));
        Assert.False(model.Refreshes);
        Assert.Empty(view.DeadEnds);
        (_, view) = await ListAsync(setup);
        Assert.False(view.Has("#Open"));
    }

    /// <summary>Makes a row one the exchange gave no answer for <paramref name="ago"/> before now: after five minutes it waits for a person.</summary>
    private static Action<int, PayoutWithdrawalData> NoAnswer(DateTimeOffset now, TimeSpan ago) => (i, row) =>
    {
        NotEnded(row);
        row.State = PayoutWithdrawalState.Unknown;
        row.RequestedAt = now - ago;
        row.CreatedAt = now - ago - TimeSpan.FromMinutes(1000 - i);
        row.LookupUntil = now.AddDays(1);
    };

    [Fact]
    public async Task What_needs_a_person_is_listed_up_to_a_bound_the_decisions_first_and_the_rest_is_counted()
    {
        var setup = await SetupAsync();
        var now = setup.Host.Time.Now;
        // 60 withdrawals without an answer for ten minutes, 5 duplicates nobody noted, and others that need nobody.
        var deciding = await WithdrawalsAsync(setup, 60, now, NoAnswer(now, TimeSpan.FromMinutes(10)), name: "ask");
        var unnoted = await WithdrawalsAsync(setup, 5, now.AddDays(-30), (_, row) => row.State = PayoutWithdrawalState.Duplicate, name: "dup");
        await WithdrawalsAsync(setup, 20, now.AddDays(-20));
        await WithdrawalsAsync(setup, 4, now, NoAnswer(now, TimeSpan.FromMinutes(2)), name: "young");

        var (model, view) = await ListAsync(setup);
        Assert.Equal(PayoutPages.NeedsYouLength, model.NeedsYou.Count);
        // The oldest decisions first: a duplicate, which only has to be noted, waits behind every one of them.
        Assert.Equal(deciding.OrderBy(r => r.CreatedAt).Take(50).Select(r => r.Id), Ids(model.NeedsYou));
        Assert.Equal(15, model.NeedsYouMore);
        Assert.Equal(50, view.Count("#NeedsYou li"));
        Assert.StartsWith("15 more need you. These are the oldest.", view.TextOf("#NeedsYouMore"));
        // Four are on their way and may still be answered: the page keeps loading itself.
        Assert.True(model.Refreshes);
        Assert.Empty(view.DeadEnds);

        // The same count on every list of the page.
        (model, _) = await ListAsync(setup, show: "open", skip: 50);
        Assert.Equal((50, 15), (model.NeedsYou.Count, model.NeedsYouMore));
        (model, _) = await ListAsync(setup, state: "Failed");
        Assert.Equal((50, 15), (model.NeedsYou.Count, model.NeedsYouMore));

        // With 48 decisions left, two of the duplicates fit, the oldest first, and three are counted.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'ask-%' AND \"Id\" > 'ask-00048'");
        (model, view) = await ListAsync(setup);
        Assert.Equal([.. deciding.Take(48).OrderBy(r => r.CreatedAt).Select(r => r.Id), unnoted[0].Id, unnoted[1].Id], Ids(model.NeedsYou));
        Assert.Equal(3, model.NeedsYouMore);
        Assert.StartsWith("3 more need you.", view.TextOf("#NeedsYouMore"));

        // Once all of them fit, nothing more is said.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'ask-%' AND \"Id\" > 'ask-00045'");
        (model, view) = await ListAsync(setup);
        Assert.Equal((50, 0), (model.NeedsYou.Count, model.NeedsYouMore));
        Assert.False(view.Has("#NeedsYouMore"));
        // And a store whose withdrawals all wait for a person has nothing to load itself again for.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'young-%'");
        (model, view) = await ListAsync(setup);
        Assert.False(model.Refreshes);
        Assert.Null(ListAddresses.Refresh(view));
    }

    [Fact]
    public async Task What_the_database_is_asked_for_as_needing_a_person_is_what_the_rules_for_one_withdrawal_say()
    {
        var setup = await SetupAsync();
        var now = setup.Host.Time.Now;
        // Every state, with every kind of age, mark and note that decides whether a withdrawal needs a
        // person; no age is nearer than a minute to the moment it starts to count.
        var rows = new List<PayoutWithdrawalData>();
        var stores = 0;
        foreach (var state in Enum.GetValues<PayoutWithdrawalState>())
        foreach (var requested in new TimeSpan?[] { null, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6), TimeSpan.FromHours(25) })
        foreach (var absent in new TimeSpan?[] { null, TimeSpan.FromMinutes(30), TimeSpan.FromHours(2) })
        foreach (var lookupUntil in new TimeSpan?[] { null, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1) })
        foreach (var synced in new[] { null, PayoutWithdrawals.InProgressMark, PayoutWithdrawals.CompletedMark, PayoutWithdrawals.CancelledMark })
        foreach (var noted in new[] { false, true })
        foreach (var (raw, error) in new (string?, string?)[] { (null, null), (SettlementBooking.LeftByPersonStatus, "Only 3 USDT left the account."), (SettlementBooking.LeftByPersonStatus, null), ("done", "said") })
        foreach (var (mode, fee) in new (PayoutFeeMode, decimal?)[] { (PayoutFeeMode.OnTop, 2m), (PayoutFeeMode.FromAmount, null), (PayoutFeeMode.FromAmount, 1m), (PayoutFeeMode.FromAmount, 2m) })
        {
            var i = rows.Count;
            if (i % 50 == 0)
                stores++;
            rows.Add(new PayoutWithdrawalData
            {
                Id = $"rule-{i:D6}", PayoutId = $"payout-rule-{i:D6}", StoreId = $"store-rule-{stores:D4}", AccountId = setup.Account.Id,
                AccountKey = setup.Account.AccountKey, HoldKey = setup.Account.AccountKey, Asset = "USDT", NetworkId = "tron", Chain = "TRX",
                Address = TronAddress, PayoutAmount = 25m, RequestAmount = 25m, ConfirmedFee = 1m, FeeMode = mode, ClientId = $"client-rule-{i:D6}",
                State = state, SyncedState = synced, RawStatus = raw, Error = error, Fee = fee, StartedBy = User,
                RequestedAt = now - requested, AbsentSeenAt = now - absent, LookupUntil = now + lookupUntil, NotedAt = noted ? now : null,
                // Not in the order of the ids, so that "the oldest first" is told by the time alone.
                CreatedAt = now.AddDays(-2).AddSeconds(i * 7919 % 86_400), UpdatedAt = now,
                FinishedAt = state is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued or PayoutWithdrawalState.Sending
                    or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown ? null : now
            });
        }
        await using (var db = database.CreateContext())
        {
            db.PayoutWithdrawals.AddRange(rows);
            await db.SaveChangesAsync();
        }
        // The page reads the clock of the database, which the test's clock was set from a moment ago.
        var read = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));
        Assert.InRange(read - now, TimeSpan.Zero, TimeSpan.FromSeconds(50));

        var pages = setup.Host.Get<PayoutPages>();
        var needing = 0;
        foreach (var store in rows.GroupBy(r => r.StoreId))
        {
            var decisions = store.Where(r => PayoutWithdrawals.NeedsDecision(r, read) is not null).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal);
            var notes = store.Where(r => PayoutWithdrawals.NeedsDecision(r, read) is null && PayoutWithdrawals.NeedsPerson(r, read))
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal);
            string[] expected = [.. decisions.Select(r => r.Id), .. notes.Select(r => r.Id)];
            needing += expected.Length;

            var model = await pages.ReadListAsync(store.Key);
            Assert.Equal(expected, Ids(model.NeedsYou));
            Assert.Equal(0, model.NeedsYouMore);
            Assert.All(model.NeedsYou, row => Assert.True(row.NeedsPerson));
            // The short list of the Settlement page counts the same rows, and lists the first of them.
            await using var db = database.CreateContext();
            var part = await PayoutPages.ReadShortListAsync(db, store.Key);
            Assert.Equal(expected.Take(PayoutPages.ShortLength), Ids(part.NeedsYou));
            Assert.Equal(expected.Length - part.NeedsYou.Count, part.NeedsYouMore);
        }
        // The rows held both kinds, and rows that need nobody.
        Assert.InRange(needing, 1000, rows.Count - 1000);
        Assert.Contains(rows, r => PayoutWithdrawals.NeedsDecision(r, read) is not null && PayoutWithdrawals.Difference(r, "") is not null && r.NotedAt is null);
    }

    [Fact]
    public async Task The_page_loads_itself_again_as_the_list_it_is_with_its_filters_its_page_and_its_size()
    {
        var setup = await SetupAsync();
        await WithdrawalsAsync(setup, 130, Day(10), (i, row) => row.Asset = i % 2 == 0 ? "USDC" : "USDT");
        await WithdrawalsAsync(setup, 120, Day(13), (_, row) => NotEnded(row), name: "open");

        // The plain list loads itself again as the plain list.
        var (model, view) = await ListAsync(setup);
        Assert.True(model.Refreshes);
        var again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal(15, again.Seconds);
        Assert.Equal((ListPath, 0, ""), (again.Address.Path, again.Address.Query.Count, again.Address.Fragment));

        // A narrowed list on its second page in another size: the same list, page and size.
        (model, view) = await ListAsync(setup, state: "Completed", asset: "USDC", from: "2026-01-10", to: "2026-01-10", tz: "Asia/Tokyo", skip: 50, count: 100);
        again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal(15, again.Seconds);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["state"] = "Completed", ["asset"] = "USDC", ["from"] = "2026-01-10", ["to"] = "2026-01-10", ["tz"] = "Asia/Tokyo", ["skip"] = "50",
                ["count"] = "100"
            }.OrderBy(pair => pair.Key),
            again.Address.Query.OrderBy(pair => pair.Key));
        // No part of the page is named: an address that differs only in that would scroll and load nothing.
        Assert.Equal("", again.Address.Fragment);
        var (reloaded, _) = await OpenAsync(setup, again.Address, part: "");
        Assert.Equal(Ids(model.Ended), Ids(reloaded.Ended));
        Assert.Equal((50, 100), (reloaded.Pager!.Skip, reloaded.Pager.Count));
        Assert.Equal("USDC", reloaded.Filter.Asset);

        // The payout somebody is watching.
        (_, view) = await ListAsync(setup, payout: "payout-open-00007");
        again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal("payout-open-00007", Assert.Single(again.Address.Query).Value);

        // The list of the ones that have not ended, on its third page.
        (model, view) = await ListAsync(setup, show: "open", skip: 100);
        again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal(new Dictionary<string, string> { ["show"] = "open", ["skip"] = "100" }.OrderBy(pair => pair.Key), again.Address.Query.OrderBy(pair => pair.Key));
        (reloaded, _) = await OpenAsync(setup, again.Address, part: "");
        Assert.True(reloaded.ShowsOpen);
        Assert.Equal(Ids(model.Open), Ids(reloaded.Open));

        // What could not be read is not asked for again every fifteen seconds.
        (_, view) = await ListAsync(setup, state: "nonsense", from: "never", skip: -5, count: 7);
        again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Empty(again.Address.Query);
    }

    [Fact]
    public async Task The_Settlement_page_shows_the_first_withdrawals_of_each_list_counts_the_rest_and_links_to_the_whole_list()
    {
        var setup = await SetupAsync();
        setup.Host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = "payer@example.com", [User] = "owner@example.com" };
        var now = setup.Host.Time.Now;
        var open = await WithdrawalsAsync(setup, 30, Day(13), (_, row) => NotEnded(row), name: "open");
        var ended = await WithdrawalsAsync(setup, 30, Day(10));
        var deciding = await WithdrawalsAsync(setup, 25, now, NoAnswer(now, TimeSpan.FromMinutes(10)), name: "ask");
        async Task<(SettlementPageViewModel Model, RenderedView View)> SettlementAsync(bool mayManagePayouts = true, int skip = 0, string? state = null)
        {
            var controller = Pages.Arm(new UIExchangePaySettlementController(setup.Host.Get<SettlementOverview>(), setup.Host.Get<SettlementDecisions>(),
                setup.Host.Get<SettlementLedger>(), new PlainLocalizer()), Store);
            if (!mayManagePayouts)
                ViewRenderer.Refuse(controller.HttpContext, Policies.CanManagePayouts);
            var result = await controller.Settlement(state: state, skip: skip);
            return (Pages.Model<SettlementPageViewModel>(result),
                await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
        }

        var (model, view) = await SettlementAsync();
        var payouts = Assert.IsType<PayoutWithdrawalsViewModel>(model.Payouts);
        Assert.True(payouts.Short);
        // "Needs you" lists the ten oldest and counts the others in the database.
        Assert.Equal(deciding.OrderBy(r => r.CreatedAt).Take(10).Select(r => r.Id), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Payout).Select(n => n.PayoutWithdrawalId));
        Assert.Equal(15, model.MorePayoutsNeedYou);
        Assert.Equal(11, view.Count("#NeedsYou li"));
        Assert.Equal("More payout withdrawals need you than are listed here.", view.TextOf("#MorePayoutsNeedYou span"));
        Assert.Equal("15 more on the payouts page", view.TextOf("#MorePayoutsNeedYou a"));
        Assert.Equal($"{ListPath}#NeedsYou", view.Attribute("#MorePayoutsNeedYou a", "href"));
        // The part "Payout withdrawals": the first ten of what has not ended, the ten that ended last.
        Assert.Equal(PayoutPages.ShortLength, payouts.Open.Count);
        Assert.Equal(45, payouts.OpenMore);
        Assert.Equal(10, view.Count("#PayoutsOpen tbody tr"));
        Assert.StartsWith("45 more have not ended. These are the oldest.", view.TextOf("#PayoutsOpenMore"));
        Assert.Equal($"{ListPath}?show=open#Open", view.Attribute("#PayoutsOpenMore a", "href"));
        Assert.Equal(ended.AsEnumerable().Reverse().Take(10).Select(r => r.Id), Ids(payouts.Ended));
        Assert.Equal(10, view.Count("#PayoutsEnded tbody tr"));
        Assert.Equal("These are the first of each list.", view.TextOf("#PayoutsAll span"));
        Assert.Equal("All payout withdrawals", view.TextOf("#PayoutsAll a"));
        Assert.Equal(ListPath, view.Attribute("#PayoutsAll a", "href"));
        // It is a part of another page: no filter, no pager and no second switch of the dates.
        Assert.False(view.Has("#PayoutsFilter") || view.Has("#EndedPager") || view.Has("#OpenPager"));
        Assert.False(view.Has("#PayoutsOpen .switch-time-format") || view.Has("#PayoutsEnded .switch-time-format"));
        Assert.True(view.Count(".switch-time-format") <= 1);
        Assert.Empty(view.DeadEnds);
        Assert.NotEmpty(open);

        // The page of the runs and its filters change nothing about this part.
        var (other, otherView) = await SettlementAsync(skip: 50, state: "Failed");
        Assert.Equal(Ids(payouts.Ended), Ids(other.Payouts!.Ended));
        Assert.Equal(15, other.MorePayoutsNeedYou);
        Assert.Equal(view.TextOf("#PayoutsAll"), otherView.TextOf("#PayoutsAll"));

        // A person who may not manage payouts reads the counts and gets no link.
        (_, view) = await SettlementAsync(mayManagePayouts: false);
        Assert.False(view.Has("#MorePayoutsNeedYou a") || view.Has("#PayoutsOpenMore a") || view.Has("#PayoutsAll a"));
        Assert.Contains("15 more, for a person who may manage payouts", view.TextOf("#MorePayoutsNeedYou"));
        Assert.StartsWith("45 more have not ended.", view.TextOf("#PayoutsOpenMore"));
        Assert.Contains("The whole list is for a person who may manage payouts.", view.TextOf("#PayoutsAll"));
        Assert.Empty(view.DeadEnds);

        // With no more than fit, nothing is counted and the link to the whole list stays.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" > 'ask-00010' AND \"Id\" LIKE 'ask-%'");
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'open-%'");
        (model, view) = await SettlementAsync();
        Assert.Equal(0, model.MorePayoutsNeedYou);
        Assert.Equal(10, view.Count("#NeedsYou li"));
        Assert.False(view.Has("#MorePayoutsNeedYou") || view.Has("#PayoutsOpenMore"));
        Assert.True(view.Has("#PayoutsAll a"));
    }

    [Fact]
    public async Task The_payout_pages_ask_for_the_right_to_manage_payouts_and_hide_the_settings_tabs_from_who_lacks_them()
    {
        var type = typeof(UIExchangePayPayoutsController);
        var authorize = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>());
        Assert.Equal((Policies.CanManagePayouts, BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie), (authorize.Policy, authorize.AuthenticationSchemes));
        Assert.Equal(typeof(ExchangePayPageController), type.BaseType);
        Assert.Single(type.GetCustomAttributes(typeof(AutoValidateAntiforgeryTokenAttribute), inherit: true));
        Assert.Equal(ExchangePayConstants.StoreRoutePrefix, Assert.Single(type.GetCustomAttributes(typeof(RouteAttribute), inherit: true).Cast<RouteAttribute>()).Template);
        // No action of the controller asks for less or for something else.
        Assert.DoesNotContain(type.GetMethods().Where(m => m.DeclaringType == type),
            m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), false).Length > 0 || m.GetCustomAttributes(typeof(AuthorizeAttribute), false).Length > 0);
        // The pages for settings keep their own right.
        Assert.Equal(Policies.CanModifyStoreSettings,
            Assert.Single(typeof(ExchangePayStoreController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>()).Policy);

        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Gateway.Put(Store, "p2", "USDT", 25m, Destination);

        // A person who may manage payouts and nothing else: the pages work and show no tab of the settings.
        foreach (var (action, page) in new (string, Func<UIExchangePayPayoutsController, Task<IActionResult>>)[]
                 {
                     (nameof(UIExchangePayPayoutsController.Withdrawals), c => c.Withdrawals()),
                     (nameof(UIExchangePayPayoutsController.Withdrawal), c => c.Withdrawal(started.RowId!)),
                     (nameof(UIExchangePayPayoutsController.Send), c => c.Send(["p2"]))
                 })
        {
            var controller = PayoutPage(setup);
            var all = await ViewRenderer.Default.RenderAsync(controller, action, await page(controller));
            Assert.Contains("Accounts", all.TextsOf("a"));
            Assert.Empty(all.DeadEnds);

            var payer = PayoutPage(setup);
            ViewRenderer.Refuse(payer.HttpContext, Policies.CanModifyStoreSettings);
            var only = await ViewRenderer.Default.RenderAsync(payer, action, await page(payer));
            Assert.DoesNotContain("Accounts", only.TextsOf("a"));
            Assert.DoesNotContain("Settings", only.TextsOf("a"));
            Assert.DoesNotContain(only.Parts("a").Select(a => a.Attribute("href")), href => href == $"/plugins/{Store}/exchangepay");
            Assert.Empty(only.DeadEnds);
        }
    }

    [Fact]
    public async Task The_Settlement_page_says_nothing_about_payouts_until_one_was_sent_and_links_only_who_may_manage_them()
    {
        var setup = await SetupAsync();
        setup.Host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = "payer@example.com", [User] = "owner@example.com" };
        UIExchangePaySettlementController Settlement() =>
            Pages.Arm(new UIExchangePaySettlementController(setup.Host.Get<SettlementOverview>(), setup.Host.Get<SettlementDecisions>(),
                setup.Host.Get<SettlementLedger>(), new PlainLocalizer()), Store);
        async Task<(SettlementPageViewModel Model, RenderedView View)> SettlementAsync(bool mayManagePayouts = true)
        {
            var controller = Settlement();
            if (!mayManagePayouts)
                ViewRenderer.Refuse(controller.HttpContext, Policies.CanManagePayouts);
            var result = await controller.Settlement();
            return (Pages.Model<SettlementPageViewModel>(result),
                await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
        }

        // A store that never sent a payout from an exchange account sees nothing new.
        var (model, view) = await SettlementAsync();
        Assert.Null(model.Payouts);
        Assert.False(view.Has("#PayoutWithdrawals"));
        Assert.DoesNotContain("ayout", view.Text);

        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));

        (model, view) = await SettlementAsync();
        var line = Assert.Single(model.NeedsYou, n => n.Kind == NeedsYouKind.Payout);
        Assert.Equal(row.Id, line.PayoutWithdrawalId);
        Assert.StartsWith($"Payout of 25 USDT from {setup.Account.View.Label}: OKX did not answer a withdrawal of 25 USDT at ", line.Sentence);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}", view.Attribute("#NeedsYou a", "href"));
        Assert.True(view.Has("#PayoutWithdrawals"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}", view.Attribute("#PayoutsOpen a", "href"));
        Assert.Empty(view.DeadEnds);

        // A person who may change the settings and not manage payouts reads the line and gets no link.
        (_, view) = await SettlementAsync(mayManagePayouts: false);
        Assert.Contains("OKX did not answer a withdrawal of 25 USDT", view.TextOf("#NeedsYou"));
        Assert.Contains("For a person who may manage payouts", view.TextOf("#NeedsYou"));
        Assert.False(view.Has("#NeedsYou a"));
        Assert.False(view.Has("#PayoutsOpen a"));
        Assert.Contains("No answer", view.TextOf("#PayoutsOpen"));
    }

    [Fact]
    public async Task A_pause_for_a_withdrawal_that_turned_up_links_to_that_withdrawal()
    {
        var setup = await SetupAsync();
        var row = await NotSentAsync(setup);
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);
        Assert.NotEmpty(await LatePausesAsync(setup));

        var controller = Pages.Arm(new UIExchangePaySettlementController(setup.Host.Get<SettlementOverview>(), setup.Host.Get<SettlementDecisions>(),
            setup.Host.Get<SettlementLedger>(), new PlainLocalizer()), Store);
        var result = await controller.Settlement();
        var pause = Assert.Single(Pages.Model<SettlementPageViewModel>(result).Pauses, p => p.Reason == SettlementPauseReason.LateResult);
        Assert.Equal(row.Id, pause.PayoutWithdrawalId);
        var view = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}", view.Attribute($"#Pause-{pause.Id} a", "href"));
        Assert.Equal("Look at the withdrawal.", view.TextOf($"#Pause-{pause.Id} a"));
    }
}
