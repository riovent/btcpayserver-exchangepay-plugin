using System.Globalization;
using System.Text.RegularExpressions;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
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
        Pages.Redirect(await empty.Happened(row.Id, page.Seen, " ", null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal(SettlementDecisions.NoIdText, Pages.StatusText(empty));

        // The exchange cannot show the withdrawal by its id: the second form takes the person's word.
        var controller = PayoutPage(setup);
        var result = await controller.Happened(row.Id, page.Seen, " wd-777 ", null);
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
        Pages.Redirect(await controller.Happened(row.Id, page.Seen, own, null), nameof(UIExchangePayPayoutsController.Withdrawal));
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

        // The funds are back: no box is asked for.
        setup.Money.SetBalance("USDT", 1000m);
        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.FailedAtExchange(row.Id, model.Seen, false, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as failed at the exchange. Nothing left the account for it.", Pages.StatusText(controller));
        Assert.Equal(PayoutWithdrawalState.Failed, (await RowAsync(row.Id)).State);
        Assert.Contains("The withdrawal failed at the exchange, payer@example.com", (await WithdrawalPageAsync(setup, row.Id)).View.TextOf("#Decisions"));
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
