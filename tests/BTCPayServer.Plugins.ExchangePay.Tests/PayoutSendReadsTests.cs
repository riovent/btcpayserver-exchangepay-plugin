using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the page "Send from an exchange account" and a press on it ask the exchanges: every paying account
/// once for its networks and once for its balances, however many payouts there are, the accounts side by
/// side, and none of them waited for longer than the page's patience.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private const string TimedOut = "The exchange did not answer in time.";

    private static PayoutDestination Parsed(string destination = Destination)
    {
        Assert.True(PayoutDestination.TryParse(destination, out var parsed, out var error), error);
        return parsed!;
    }

    private Task<TestAccount> AddCheaperAsync(Setup setup, string uid = "uid-cheaper", decimal balance = 1000m) =>
        AddPayingAsync(setup.Host, Store, "whitebit", balance, fake =>
            fake.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 0.5m, withdrawMin: 5m, withdrawPrecision: 2), uid: uid);

    /// <summary>The Send page's figures, read with a patience of the test's choosing.</summary>
    private static async Task<PayoutSendViewModel> SendModelAsync(Setup setup, TimeSpan patience, params string[] payoutIds)
    {
        var controller = PayoutPage(setup);
        controller.AccountPatience = patience;
        return Pages.Model<PayoutSendViewModel>(await controller.Send(payoutIds));
    }

    /// <summary>How often the account's exchange was asked for its networks and for its balances so far.</summary>
    private static (int Networks, int Balances) Asked(TestAccount account) => (account.Exchange.NetworkCalls, account.Exchange.Money.BalanceCalls);

    private static (int Networks, int Balances) Since(TestAccount account, (int Networks, int Balances) before) =>
        (account.Exchange.NetworkCalls - before.Networks, account.Exchange.Money.BalanceCalls - before.Balances);

    // ---- The page -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Send_page_asks_each_paying_account_once_however_many_payouts_it_shows()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        var ids = Enumerable.Range(1, 7).Select(i => $"p{i}").ToArray();
        foreach (var id in ids)
            setup.Gateway.Put(Store, id, "USDT", 20m + int.Parse(id[1..]), Destination);
        var (first, second) = (Asked(setup.Account), Asked(cheaper));

        var (model, _) = await SendPageAsync(setup, ids);

        Assert.Equal((1, 1), Since(setup.Account, first));
        Assert.Equal((1, 1), Since(cheaper, second));
        Assert.Equal("USDT", setup.Money.BalanceReads[^1]);
        Assert.Equal(ids, model.Payouts.Select(p => p.PayoutId));
        Assert.All(model.Payouts, p =>
        {
            Assert.Equal([cheaper.Id, setup.Account.Id], p.Offers.Select(o => o.AccountId));
            Assert.Equal([p.Amount!.Value + 0.5m, p.Amount.Value + 1m], p.Offers.Select(o => o.Total));
            Assert.Empty(p.Refusals);
        });
    }

    [Fact]
    public async Task Payouts_in_two_assets_are_one_balance_read_that_names_both()
    {
        var setup = await SetupAsync(configure: fake => fake.Offer("USDC", "tron", "TRX", withdrawFee: 2m, withdrawMin: 5m, withdrawPrecision: 2));
        setup.Money.SetBalance("USDC", 30m);
        setup.Gateway.Put(Store, "tether", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "coin", "USDC", 25m, Destination);
        setup.Gateway.Put(Store, "coin-big", "USDC", 29m, Destination);
        setup.Gateway.Put(Store, "tether-2", "USDT", 40m, Destination);
        var before = Asked(setup.Account);

        var (model, _) = await SendPageAsync(setup, "tether", "coin", "coin-big", "tether-2");

        Assert.Equal((1, 1), Since(setup.Account, before));
        Assert.Equal("USDC,USDT", setup.Money.BalanceReads[^1]);
        // Each payout is held against the balance of its own asset.
        Assert.Equal([26m, 27m, 41m], model.Payouts.Where(p => p.CanSend).Select(p => Assert.Single(p.Offers).Total));
        var big = Assert.Single(model.Payouts, p => !p.CanSend);
        Assert.Equal("coin-big", big.PayoutId);
        Assert.Equal(string.Format(PayoutPlanner.NotFreeText, "OKX", "30", "USDC", "31", "1"), Assert.Single(big.Refusals).Reason);
    }

    [Fact]
    public async Task Every_payout_of_the_page_is_judged_alone_from_the_one_reading()
    {
        var setup = await SetupAsync(balance: 30m);
        await AddPoolAsync(setup, 4m, OtherStore);
        setup.Gateway.Put(Store, "fits", "USDT", 20m, Destination);
        setup.Gateway.Put(Store, "too-big", "USDT", 26m, Destination);
        setup.Gateway.Put(Store, "to-the-cent", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "too-small", "USDT", 2m, Destination);
        var before = Asked(setup.Account);

        var (model, _) = await SendPageAsync(setup, "fits", "too-big", "to-the-cent", "too-small");

        Assert.Equal((1, 1), Since(setup.Account, before));
        Assert.Equal(["fits", "to-the-cent"], model.Payouts.Where(p => p.CanSend).Select(p => p.PayoutId));
        // 30 at the exchange, 4 of it another store's: 26 is free, and a payout of 26 takes 27.
        Assert.Equal(string.Format(PayoutPlanner.NotFreeText, "OKX", "30", "USDT", "27", "1"),
            Assert.Single(model.Payouts.Single(p => p.PayoutId == "too-big").Refusals).Reason);
        Assert.Equal(string.Format(PayoutPlanner.BelowMinimumText, "OKX", "5", "USDT", "Tron (TRC20)"),
            Assert.Single(model.Payouts.Single(p => p.PayoutId == "too-small").Refusals).Reason);
    }

    [Fact]
    public async Task The_Send_page_shows_every_payout_the_networks_as_the_exchange_names_them_now()
    {
        var setup = await SetupAsync();
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        // The exchange changed its fee since the account's networks were last read.
        setup.Account.Exchange.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 1.5m, withdrawMin: 5m, withdrawPrecision: 2);
        var before = Asked(setup.Account);

        var (model, _) = await SendPageAsync(setup, "p1", "p2", "p3");

        Assert.Equal((1, 1), Since(setup.Account, before));
        Assert.Equal([1.5m, 1.5m, 1.5m], model.Payouts.Select(p => Assert.Single(p.Offers).Fee));
    }

    [Fact]
    public async Task An_account_whose_balance_cannot_be_read_is_asked_once_and_says_so_at_every_payout()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        setup.Money.BalanceError = FakeMoneyDesk.Refusal(message: "Busy.");
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var (first, second) = (Asked(setup.Account), Asked(cheaper));

        var (model, _) = await SendPageAsync(setup, "p1", "p2", "p3");

        Assert.Equal((1, 1), Since(setup.Account, first));
        Assert.Equal((1, 1), Since(cheaper, second));
        Assert.All(model.Payouts, p =>
        {
            Assert.Equal(cheaper.Id, Assert.Single(p.Offers).AccountId);
            var refusal = Assert.Single(p.Refusals);
            Assert.Equal(setup.Account.View.Label, refusal.AccountLabel);
            Assert.StartsWith(string.Format(PayoutPlanner.BalanceFailedText, ""), refusal.Reason);
            Assert.Contains("Busy.", refusal.Reason);
        });
    }

    [Fact]
    public async Task An_account_whose_networks_cannot_be_read_is_asked_once_and_not_for_its_balance()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        setup.Account.Exchange.NetworksError = FakeMoneyDesk.Refusal(message: "Down for maintenance.");
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var (first, second) = (Asked(setup.Account), Asked(cheaper));

        var (model, _) = await SendPageAsync(setup, "p1", "p2", "p3");

        Assert.Equal((1, 0), Since(setup.Account, first));
        Assert.Equal((1, 1), Since(cheaper, second));
        Assert.All(model.Payouts, p =>
        {
            Assert.Equal(cheaper.Id, Assert.Single(p.Offers).AccountId);
            var reason = Assert.Single(p.Refusals).Reason;
            Assert.StartsWith(string.Format(PayoutPlanner.CatalogueFailedText, ""), reason);
            Assert.Contains("Down for maintenance.", reason);
        });
    }

    [Fact]
    public async Task An_account_whose_balance_does_not_come_is_waited_for_no_longer_than_the_patience()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.Money.BeforeBalance = async (_, stop) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            catch (OperationCanceledException)
            {
                givenUp.TrySetResult();
                throw;
            }
        };
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var before = Asked(setup.Account);

        var watch = Stopwatch.StartNew();
        var model = await SendModelAsync(setup, TimeSpan.FromMilliseconds(400), "p1", "p2", "p3");

        // Far from the page's own 45 seconds: the account that answers is shown, the other is named.
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(20));
        Assert.Equal((1, 1), Since(setup.Account, before));
        Assert.All(model.Payouts, p =>
        {
            Assert.True(p.CanSend);
            Assert.Equal(cheaper.Id, Assert.Single(p.Offers).AccountId);
            Assert.Equal(string.Format(PayoutPlanner.BalanceFailedText, TimedOut), Assert.Single(p.Refusals).Reason);
        });
        // The exchange is not left with a request nobody waits for.
        await givenUp.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_account_whose_networks_do_not_come_is_waited_for_no_longer_than_the_patience_and_its_read_goes_on()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        setup.Account.Exchange.BeforeNetworks = async stop =>
        {
            try
            {
                await release.Task.WaitAsync(stop);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
                throw;
            }
        };
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var before = Asked(setup.Account);

        var watch = Stopwatch.StartNew();
        var model = await SendModelAsync(setup, TimeSpan.FromMilliseconds(400), "p1", "p2", "p3");

        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(20));
        Assert.Equal((1, 0), Since(setup.Account, before));
        Assert.All(model.Payouts, p =>
        {
            Assert.Equal(cheaper.Id, Assert.Single(p.Offers).AccountId);
            Assert.Equal(string.Format(PayoutPlanner.CatalogueFailedText, TimedOut), Assert.Single(p.Refusals).Reason);
        });

        // The read of the networks has a life of its own: the next page finds it under way, or done.
        Assert.False(stopped);
        release.SetResult();
        Assert.Null(await setup.Host.CatalogueReader.ReadInBackgroundAsync(setup.Account.Id, TestContext.Current.CancellationToken));
        var (again, _) = await SendPageAsync(setup, "p1");
        Assert.Equal(2, Assert.Single(again.Payouts).Offers.Count);
    }

    [Fact]
    public async Task The_paying_accounts_are_asked_side_by_side()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        // Each balance read is answered only once the other one has arrived as well.
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Meet(IReadOnlyCollection<string>? assets, CancellationToken stop)
        {
            if (Interlocked.Increment(ref arrived) == 2)
                both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(20), stop);
        }
        setup.Money.BeforeBalance = Meet;
        cheaper.Exchange.Money.BeforeBalance = Meet;
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "p2", "USDT", 26m, Destination);

        var model = await SendModelAsync(setup, TimeSpan.FromSeconds(60), "p1", "p2");

        Assert.Equal(2, arrived);
        Assert.All(model.Payouts, p =>
        {
            Assert.Equal(2, p.Offers.Count);
            Assert.Empty(p.Refusals);
        });
    }

    [Fact]
    public async Task No_more_than_eight_paying_accounts_are_asked_at_once()
    {
        var setup = await SetupAsync();
        var accounts = new List<TestAccount> { setup.Account };
        for (var i = 0; i < PayoutPages.AccountsAtOnce + 3; i++)
            accounts.Add(await AddPayingAsync(setup.Host, Store, i % 2 == 0 ? "okx" : "whitebit", 1000m, uid: $"uid-many-{i}"));
        // The first eight are answered a moment after the eighth arrived: time enough for a ninth to arrive too.
        var (inside, most) = (0, 0);
        var gate = new object();
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Count(IReadOnlyCollection<string>? assets, CancellationToken stop)
        {
            lock (gate)
            {
                inside++;
                most = Math.Max(most, inside);
                if (inside == PayoutPages.AccountsAtOnce)
                    _ = Task.Delay(TimeSpan.FromMilliseconds(400), CancellationToken.None).ContinueWith(_ => open.TrySetResult(), TaskScheduler.Default);
            }
            try
            {
                await open.Task.WaitAsync(TimeSpan.FromSeconds(10), stop);
            }
            finally
            {
                lock (gate)
                    inside--;
            }
        }
        foreach (var account in accounts)
            account.Exchange.Money.BeforeBalance = Count;
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        var model = await SendModelAsync(setup, TimeSpan.FromSeconds(60), "p1");

        Assert.Equal(PayoutPages.AccountsAtOnce, most);
        var payout = Assert.Single(model.Payouts);
        Assert.Equal(accounts.Count, payout.Offers.Count);
        Assert.Empty(payout.Refusals);
    }

    [Fact]
    public async Task The_page_s_own_limit_still_ends_a_page_no_account_answers_for()
    {
        var setup = await SetupAsync();
        setup.Money.BeforeBalance = (_, stop) => Task.Delay(Timeout.Infinite, stop);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        var controller = PayoutPage(setup);
        controller.ExchangeTimeout = TimeSpan.FromMilliseconds(300);
        controller.AccountPatience = TimeSpan.FromSeconds(60);

        var result = await controller.Send(["p1"]);

        Assert.Empty(Pages.Model<PayoutSendViewModel>(result).Payouts);
        Assert.Equal([UIExchangePayPayoutsController.PageTimedOutText],
            controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
    }

    // ---- A press --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_press_asks_each_account_once_for_all_the_payouts_it_pays()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        foreach (var id in new[] { "p1", "p2", "p3", "p4", "p5" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1", "p2", "p3", "p4", "p5");
        var (first, second) = (Asked(setup.Account), Asked(cheaper));

        // Three of the five are paid from the dearer account, the other two from the one the page proposed.
        var controller = PayoutPage(setup);
        Pages.Redirect(await controller.SendPayouts(Posted(view, input =>
        {
            foreach (var i in new[] { 0, 2, 4 })
                input.Payouts[i].AccountId = setup.Account.Id;
        })), nameof(UIExchangePayPayoutsController.Withdrawals));

        Assert.Equal((1, 1), Since(setup.Account, first));
        Assert.Equal((1, 1), Since(cheaper, second));
        var rows = await RowsAsync();
        Assert.Equal(["p1", "p3", "p5"], rows.Where(r => r.AccountId == setup.Account.Id).Select(r => r.PayoutId).Order());
        Assert.Equal(["p2", "p4"], rows.Where(r => r.AccountId == cheaper.Id).Select(r => r.PayoutId).Order());
        Assert.All(rows, r => Assert.Equal(PayoutWithdrawalState.Queued, r.State));
    }

    [Fact]
    public async Task A_press_reads_an_account_again_only_for_an_asset_it_has_not_asked_about()
    {
        var setup = await SetupAsync(configure: fake => fake.Offer("USDC", "tron", "TRX", withdrawFee: 2m, withdrawMin: 5m, withdrawPrecision: 2));
        setup.Money.SetBalance("USDC", 500m);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        setup.Gateway.Put(Store, "p2", "USDC", 25m, Destination);
        setup.Gateway.Put(Store, "p3", "USDT", 30m, Destination);
        setup.Gateway.Put(Store, "p4", "USDC", 30m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1", "p2", "p3", "p4");
        var before = Asked(setup.Account);
        var reads = setup.Money.BalanceReads.Count;

        Pages.Redirect(await PayoutPage(setup).SendPayouts(Posted(view)), nameof(UIExchangePayPayoutsController.Withdrawals));

        Assert.Equal((1, 2), Since(setup.Account, before));
        Assert.Equal(["USDT", "USDC,USDT"], setup.Money.BalanceReads.Skip(reads));
        Assert.Equal(4, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task A_press_whose_account_cannot_be_read_says_so_at_each_of_its_payouts_and_writes_the_others()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        foreach (var id in new[] { "p1", "p2", "p3" })
            setup.Gateway.Put(Store, id, "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1", "p2", "p3");
        setup.Money.BalanceError = FakeMoneyDesk.Refusal(message: "Busy.");
        var before = Asked(setup.Account);

        var controller = PayoutPage(setup);
        var result = await controller.SendPayouts(Posted(view, input =>
        {
            input.Payouts[0].AccountId = setup.Account.Id;
            input.Payouts[1].AccountId = setup.Account.Id;
        }));

        // Two starts and the page that is shown again: the account was asked for its balance once each.
        Assert.Equal(2, Since(setup.Account, before).Balances);
        var after = Pages.Model<PayoutSendViewModel>(result);
        Assert.Equal(["p1", "p2"], after.Payouts.Select(p => p.PayoutId));
        Assert.All(after.Payouts, p => Assert.StartsWith(string.Format(PayoutPlanner.BalanceFailedText, ""), p.Note));
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(("p3", cheaper.Id), (row.PayoutId, row.AccountId));
    }

    [Fact]
    public async Task A_press_waits_for_an_account_for_as_long_as_the_page_s_own_limit_allows()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1");
        // The exchange takes longer over its networks and over the balance than a page waits for one account.
        setup.Account.Exchange.BeforeNetworks = stop => Task.Delay(TimeSpan.FromMilliseconds(700), stop);
        setup.Money.BeforeBalance = (_, stop) => Task.Delay(TimeSpan.FromMilliseconds(700), stop);
        var controller = PayoutPage(setup);
        controller.AccountPatience = TimeSpan.FromMilliseconds(100);

        Pages.Redirect(await controller.SendPayouts(Posted(view)), nameof(UIExchangePayPayoutsController.Withdrawal));

        Assert.Equal(("p1", PayoutWithdrawalState.Queued), ((await RowsAsync()).Single().PayoutId, (await RowsAsync()).Single().State));
    }

    [Fact]
    public async Task The_page_shown_again_after_a_press_waits_for_an_account_no_longer_than_the_patience()
    {
        var setup = await SetupAsync();
        var cheaper = await AddCheaperAsync(setup);
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);
        var (_, view) = await SendPageAsync(setup, "p1");
        // The press is refused at once; the page that is shown again gets no answer from that account at all.
        var asked = 0;
        setup.Money.BeforeBalance = async (_, stop) =>
        {
            if (Interlocked.Increment(ref asked) == 1)
                throw FakeMoneyDesk.Refusal(message: "Busy.");
            await Task.Delay(Timeout.Infinite, stop);
        };
        var controller = PayoutPage(setup);
        controller.AccountPatience = TimeSpan.FromMilliseconds(400);

        var watch = Stopwatch.StartNew();
        var result = await controller.SendPayouts(Posted(view, input => input.Payouts[0].AccountId = setup.Account.Id));

        // Far from the page's own 45 seconds: what the press said stays, and the other account is offered.
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(20));
        Assert.Equal(2, asked);
        var payout = Assert.Single(Pages.Model<PayoutSendViewModel>(result).Payouts);
        Assert.StartsWith(string.Format(PayoutPlanner.BalanceFailedText, ""), payout.Note);
        Assert.Contains("Busy.", payout.Note);
        Assert.Equal(cheaper.Id, Assert.Single(payout.Offers).AccountId);
        Assert.Equal(string.Format(PayoutPlanner.BalanceFailedText, TimedOut), Assert.Single(payout.Refusals).Reason);
        Assert.Empty(await RowsAsync());
    }

    // ---- A reading and what left the account since ----------------------------------------------------

    [Fact]
    public async Task A_reading_that_was_kept_is_taken_anew_once_a_request_has_left_the_account()
    {
        var setup = await SetupAsync();
        var planner = setup.Host.Get<PayoutPlanner>();
        var reads = new PayoutReads();
        Task<PayoutPlanResult> PlanAsync(decimal amount) =>
            planner.PlanAsync(Store, setup.Account.Id, "USDT", Parsed(), amount, own: null, refresh: true, reads, TestContext.Current.CancellationToken);

        var first = await PlanAsync(30m);
        Assert.Equal(1000m, first.Plan!.Balance);

        // A withdrawal of the account is sent: the pretend exchange takes the 25 it was asked for.
        await StartAsync(setup, "other", 25m);
        await PassAsync(setup);
        Assert.Equal(975m, setup.Money.Balance("USDT"));
        var before = Asked(setup.Account);

        var second = await PlanAsync(30m);
        Assert.Equal(975m, second.Plan!.Balance);
        Assert.Equal((0, 1), Since(setup.Account, before));

        // Nothing has left since: the new reading holds.
        var third = await PlanAsync(40m);
        Assert.Equal((975m, 41m), (third.Plan!.Balance, third.Plan.Total));
        Assert.Equal((0, 1), Since(setup.Account, before));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_whose_own_reading_was_overtaken_by_a_request_says_so_and_keeps_nothing(bool shared)
    {
        var setup = await SetupAsync();
        var planner = setup.Host.Get<PayoutPlanner>();
        var reads = shared ? new PayoutReads() : null;
        Task<PayoutPlanResult> PlanAsync() =>
            planner.PlanAsync(Store, setup.Account.Id, "USDT", Parsed(), 30m, own: null, refresh: true, reads, TestContext.Current.CancellationToken);
        await StartAsync(setup, "other", 25m);
        // While the exchange is asked for the balance, the worker sends the withdrawal that waits.
        var once = 0;
        setup.Money.BeforeBalance = async (_, _) =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
                await PassAsync(setup);
        };

        var overtaken = await PlanAsync();

        Assert.Equal((null, PayoutPlanner.SentMeanwhileText, true), (overtaken.Plan, overtaken.Refusal, overtaken.ReadFailed));
        Assert.Equal(975m, setup.Money.Balance("USDT"));

        // Whoever asks next reads again, and is told what is there now.
        var before = Asked(setup.Account);
        var next = await PlanAsync();
        Assert.Equal(975m, next.Plan!.Balance);
        Assert.Equal(1, Since(setup.Account, before).Balances);
    }

    [Fact]
    public async Task A_plan_that_reads_alone_asks_the_exchange_every_time()
    {
        var setup = await SetupAsync();
        var planner = setup.Host.Get<PayoutPlanner>();
        var before = Asked(setup.Account);

        for (var i = 0; i < 3; i++)
            Assert.NotNull((await planner.PlanAsync(Store, setup.Account.Id, "USDT", Parsed(), 30m, own: null, refresh: true,
                TestContext.Current.CancellationToken)).Plan);

        Assert.Equal((3, 3), Since(setup.Account, before));
        Assert.Equal(["USDT", "USDT", "USDT"], setup.Money.BalanceReads.TakeLast(3));
    }
}
