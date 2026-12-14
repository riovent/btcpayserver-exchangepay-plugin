using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The page "Settlement", the page of one run and the person's decisions made from them:
/// what the pages show for each state, every decision through the page with
/// the time of the row it showed, the second form a decision asks for, and the line on a deposit's page.
/// </summary>
public sealed class SettlementPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settle-pages";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private sealed class Prices : ISettlementPrices
    {
        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(1m);

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>([]);
    }

    private sealed record Setup(TestHost Host, TestAccount Account) : IAsyncDisposable
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private async Task<Setup> SetupAsync(Action<SettlementSettings>? change = null, bool enabled = true, bool tradingWallet = false)
    {
        var host = await TestHost.CreateAsync(database, configure: services => services.AddSingleton<ISettlementPrices>(new Prices()));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = "owner@example.com" };
        var account = await host.AddAccountAsync(Store, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.SupportsTrading = true;
            fake.HasSeparateTradingWallet = tradingWallet;
            fake.Permissions = new() { CanRead = true, CanTrade = true, IpRestricted = true };
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.Price = 1m;
        if (enabled)
        {
            var settings = new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC" };
            change?.Invoke(settings);
            Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, Pages.UserId));
        }
        host.Advance(TimeSpan.FromSeconds(1));
        return new Setup(host, account);
    }

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private static UIExchangePaySettlementController Controller(TestHost host) =>
        Pages.Arm(new UIExchangePaySettlementController(host.Get<SettlementOverview>(), host.Get<SettlementDecisions>(),
            host.Get<SettlementLedger>(), new PlainLocalizer()), Store);

    private static async Task<SettlementPageViewModel> PageAsync(TestHost host) =>
        Pages.Model<SettlementPageViewModel>(await Controller(host).Settlement());

    private static async Task<SettlementRunViewModel> RunPageAsync(TestHost host, string runId) =>
        Pages.Model<SettlementRunViewModel>(await Controller(host).Run(runId));

    private static async Task<RenderedView> RenderAsync(TestHost host)
    {
        var controller = Controller(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), await controller.Settlement());
    }

    private static async Task<RenderedView> RenderRunAsync(TestHost host, string runId, IActionResult? result = null, UIExchangePaySettlementController? controller = null)
    {
        controller ??= Controller(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Run), result ?? await controller.Run(runId));
    }

    private static async Task PaidAsync(Setup setup, string id, decimal amount, string invoiceId = "inv-1")
    {
        var host = setup.Host;
        host.OpenInvoice(Store, invoiceId);
        setup.Account.Exchange.Put(host.Deposit(id, amount));
        await host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var row = await host.DepositAsync(id);
        var result = await host.Deposits.AssignDepositAsync(Store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
    }

    private async Task PassAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        await setup.Host.Get<SettlementWorker>().PassAsync();
    }

    private async Task<SettlementPoolData> PoolAsync(Setup setup, string asset = "USDT")
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.StoreId == Store && p.AccountKey == setup.Account.AccountKey && p.Asset == asset);
    }

    private async Task<SettlementRunData> RunAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == Store).OrderByDescending(r => r.CreatedAt).FirstAsync();
    }

    private async Task<SettlementStepData> StepAsync(string runId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).LastAsync();
    }

    private Task AgeStepAsync(string stepId, TimeSpan by) =>
        database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = \"RequestedAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{by.TotalSeconds} seconds' WHERE \"Id\" = '{stepId}'");

    /// <summary>A sale sent and left without an answer, old enough for a person to settle and passed once more.</summary>
    private async Task<SettlementStepData> UnknownSaleAsync(Setup setup, MoneyScript script)
    {
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(script);
        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        await PassAsync(setup);
        var run = await RunAsync();
        var step = await StepAsync(run.Id);
        Assert.Equal(SettlementStepState.Unknown, step.State);
        await AgeStepAsync(step.Id, MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromSeconds(1));
        await PassAsync(setup);
        setup.Money.LookupError = null;
        return await StepAsync(run.Id);
    }

    // ---- The page ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_that_does_not_settle_sees_why_and_no_button_to_settle()
    {
        await using var setup = await SetupAsync(enabled: false);

        var model = await PageAsync(setup.Host);
        Assert.False(model.Enabled);
        Assert.Empty(model.Pools);
        Assert.Empty(model.OpenRuns);

        var page = await RenderAsync(setup.Host);
        Assert.True(page.Has("#SettlementOff"));
        Assert.False(page.Has("#SettleNow"));
        Assert.False(page.Has("#Pause"));
        Assert.Equal("Settlement", page.TextOf("#SectionNav a.active"));
        Assert.Empty(page.DeadEnds);
    }

    [Fact]
    public async Task A_finished_sale_shows_in_the_history_with_what_it_sold_and_the_pools_show_what_is_left()
    {
        await using var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);

        var model = await PageAsync(setup.Host);
        Assert.True(model.Enabled);
        Assert.Empty(model.OpenRuns);
        var run = Assert.Single(model.History);
        Assert.Equal((SettlementRunState.Done, "Sold 25 USDT for 25 USDC."), (run.State, run.Sentence));
        Assert.Empty(model.NeedsYou);
        Assert.Equal([("USDC", 25m), ("USDT", 0m)], model.Pools.Select(p => (p.Asset, p.Available)).OrderBy(p => p.Asset));
        Assert.All(model.Pools, p => Assert.False(p.CanTakeOut));

        var page = await RenderAsync(setup.Host);
        Assert.Contains("Sold 25 USDT for 25 USDC.", page.TextOf("#History"));
        Assert.Equal(1, page.Count(".switch-time-format"));
        Assert.True(page.Has("#SettleNow"));
        Assert.Empty(page.DeadEnds);

        var runPage = await RenderRunAsync(setup.Host, run.Id);
        Assert.Contains("Sold 25 USDT for 25 USDC.", runPage.TextOf("#RunSentence"));
        Assert.Equal(1, runPage.Count("[id^='Step-']"));
        Assert.False(runPage.Has("[id^='Decide-']"));
        Assert.Empty(runPage.DeadEnds);
    }

    [Fact]
    public async Task Pause_and_resume_from_the_page_write_decisions_and_the_pause_names_the_user()
    {
        await using var setup = await SetupAsync();
        var controller = Controller(setup.Host);

        Pages.Redirect(await controller.Pause("stocktaking"), "Settlement");
        Assert.Contains("Settlement is paused for this store.", Pages.StatusText(controller));
        var model = await PageAsync(setup.Host);
        Assert.True(model.PausedByPerson);
        var pause = Assert.Single(model.Pauses);
        Assert.Equal($"Paused by owner@example.com on {pause.CreatedAt.UtcDateTime:yyyy-MM-dd}.", pause.Sentence);
        Assert.True(pause.LiftedByResume);

        var page = await RenderAsync(setup.Host);
        Assert.True(page.Has("#Resume"));
        Assert.False(page.Has("#Pause"));
        Assert.Contains("owner@example.com", page.TextOf("#Pauses"));

        var again = Controller(setup.Host);
        Pages.Redirect(await again.Pause(null), "Settlement");
        Assert.Contains(SettlementDecisions.AlreadyPausedText, Pages.StatusText(again));

        var resume = Controller(setup.Host);
        Pages.Redirect(await resume.Resume(null), "Settlement");
        Assert.Contains("Settlement goes on.", Pages.StatusText(resume));
        Assert.Empty((await PageAsync(setup.Host)).Pauses);
    }

    [Fact]
    public async Task A_user_no_longer_on_the_store_is_named_as_such()
    {
        await using var setup = await SetupAsync();
        await setup.Host.Get<SettlementDecisions>().PauseAsync(Store, "someone-gone");
        var pause = Assert.Single((await PageAsync(setup.Host)).Pauses);
        Assert.StartsWith($"Paused by {SettlementOverview.UnknownUserText} on ", pause.Sentence);
    }

    [Fact]
    public async Task Settle_now_from_the_page_plans_a_store_that_settles_by_hand()
    {
        await using var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        var refused = Controller(setup.Host);
        Pages.Redirect(await refused.SettleNow(null), "Settlement");
        Assert.Contains(SettlementDecisions.NothingToSettleText, Pages.StatusText(refused));

        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        Assert.Empty((await PageAsync(setup.Host)).History);

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.SettleNow(null), "Settlement");
        Assert.Contains("Every pool with something to settle is planned now.", Pages.StatusText(controller));
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single((await PageAsync(setup.Host)).History).State);
    }

    [Fact]
    public async Task A_decision_without_a_signed_in_user_is_refused()
    {
        await using var setup = await SetupAsync();
        var controller = Controller(setup.Host);
        controller.ControllerContext.HttpContext.User = new System.Security.Claims.ClaimsPrincipal();
        Assert.IsType<ForbidResult>(await controller.Pause(null));
        Assert.IsType<ForbidResult>(await controller.NewLedger(null));
        Assert.Empty((await PageAsync(setup.Host)).Pauses);
    }

    [Fact]
    public async Task A_run_of_another_store_or_no_run_is_not_found()
    {
        await using var setup = await SetupAsync();
        Assert.IsType<NotFoundResult>(await Controller(setup.Host).Run("no-such-run"));
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        var run = await RunAsync();
        var other = Pages.Arm(new UIExchangePaySettlementController(setup.Host.Get<SettlementOverview>(), setup.Host.Get<SettlementDecisions>(),
            setup.Host.Get<SettlementLedger>(), new PlainLocalizer()), "another-store");
        Assert.IsType<NotFoundResult>(await other.Run(run.Id));
    }

    // ---- Pools ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pool_stopped_after_failed_runs_needs_you_and_is_tried_again_from_the_page()
    {
        await using var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        for (var i = 1; i <= SettlementRuns.FailedRunsToStop; i++)
        {
            setup.Money.Next(MoneyScript.Refused);
            await PassAsync(setup);
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"PlanAfter\" IS NOT NULL");
        }

        var model = await PageAsync(setup.Host);
        var row = Assert.Single(model.NeedsYou);
        Assert.Equal(NeedsYouKind.PoolStopped, row.Kind);
        Assert.StartsWith($"USDT on {setup.Account.View.Label}: ", row.Sentence);
        Assert.Equal(SettlementRuns.FailedRunsToStop, model.History.Count);
        Assert.All(model.History, r => Assert.StartsWith("Failed: ", r.Sentence));
        var page = await RenderAsync(setup.Host);
        Assert.True(page.Has("#NeedsYou"));
        Assert.Empty(page.DeadEnds);

        var stale = Controller(setup.Host);
        Pages.Redirect(await stale.RetryPool(row.PoolId!, row.PoolSeen - 1, null), "Settlement");
        Assert.Contains(SettlementDecisions.PoolChangedText, Pages.StatusText(stale));

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.RetryPool(row.PoolId!, row.PoolSeen, null), "Settlement");
        Assert.Contains("The pool is planned again.", Pages.StatusText(controller));
        var pool = await PoolAsync(setup);
        Assert.Equal(0, pool.FailedRuns);
        Assert.Empty((await PageAsync(setup.Host)).NeedsYou);
    }

    [Fact]
    public async Task Taking_out_is_offered_only_on_an_account_paused_over_its_balance_and_reads_the_amount_with_a_point()
    {
        await using var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        Assert.All((await PageAsync(setup.Host)).Pools, p => Assert.False(p.CanTakeOut));

        setup.Money.SetBalance("USDT", 5m);
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PluginState\" WHERE \"Key\" = '{SettlementChecks.HourlyKey}'");
        await setup.Host.Get<SettlementChecks>().RunHourlyAsync();

        var model = await PageAsync(setup.Host);
        var pause = Assert.Single(model.Pauses);
        Assert.Equal(SettlementPauseReason.BalanceLowerThanLedger, pause.Reason);
        Assert.True(pause.ChecksBalance);
        Assert.Contains("the ledger expects at least 25", pause.Sentence);
        var pool = Assert.Single(model.Pools, p => p.Asset == "USDT");
        Assert.True(pool.CanTakeOut);
        var page = await RenderAsync(setup.Host);
        Assert.Equal(1, page.Count("#PoolsTable form"));

        var unreadable = Controller(setup.Host);
        Pages.Redirect(await unreadable.TakeOut(pool.Id, pool.Seen, "20,5", null), "Settlement");
        Assert.Contains("Enter the amount to take out, with a point for decimals.", Pages.StatusText(unreadable));

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.TakeOut(pool.Id, pool.Seen, "20", "moved to cold storage"), "Settlement");
        Assert.Contains("The amount was taken out of the pool.", Pages.StatusText(controller));
        Assert.Equal(5m, (await PoolAsync(setup)).Available);

        var lift = Controller(setup.Host);
        Pages.Redirect(await lift.LiftPause(pause.Id, looked: false, sameAccount: false, null), "Settlement");
        Assert.Contains("The pause is lifted.", Pages.StatusText(lift));
        Assert.Empty((await PageAsync(setup.Host)).Pauses);
    }

    // ---- A run that needs a person -------------------------------------------------------------------

    [Fact]
    public async Task A_lost_sale_needs_you_and_is_settled_by_its_id_from_the_run_page()
    {
        await using var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost);
        var id = Assert.Single(setup.Money.Requests).Id;

        var model = await PageAsync(setup.Host);
        var row = Assert.Single(model.NeedsYou);
        Assert.Equal((NeedsYouKind.Run, step.RunId), (row.Kind, row.RunId));
        Assert.Contains("did not answer a sale of 25 USDT", row.Sentence);
        Assert.Contains("Nothing else is sent on this account until you say whether it happened.", row.Sentence);

        var runModel = await RunPageAsync(setup.Host, step.RunId);
        var shown = Assert.Single(runModel.Steps);
        Assert.True(shown.CanSayHappened);
        Assert.True(shown.CanSayNotHappened);
        Assert.False(shown.CanCloseSale);
        var runPage = await RenderRunAsync(setup.Host, step.RunId);
        Assert.True(runPage.Has("#Decide-1"));
        Assert.Equal(2, runPage.Count("#Decide-1 form"));
        Assert.False(shown.CanSayFailedAtExchange);
        Assert.Empty(runPage.DeadEnds);

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.StepHappened(step.RunId, step.Id, shown.Seen, id, null), "Run");
        Assert.Contains("The request is settled as it happened.", Pages.StatusText(controller));
        Assert.Equal(SettlementStepState.Done, (await StepAsync(step.RunId)).State);
        await PassAsync(setup);

        var after = await PageAsync(setup.Host);
        Assert.Empty(after.NeedsYou);
        var ended = Assert.Single(after.History);
        Assert.Equal("Sold 25 USDT for 25 USDC. By owner@example.com's decision.", ended.Sentence);
        var decision = Assert.Single((await RunPageAsync(setup.Host, step.RunId)).Decisions);
        Assert.Equal(("owner@example.com", "The request happened"), (decision.Who, decision.Action));
    }

    [Fact]
    public async Task A_sale_the_exchange_cannot_find_by_id_asks_for_the_figures_on_the_run_page()
    {
        await using var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        var seen = (await RunPageAsync(setup.Host, step.RunId)).Steps.Single().Seen;

        var controller = Controller(setup.Host);
        var result = await controller.StepHappened(step.RunId, step.Id, seen, "order-77", null);
        Assert.Equal("SettlementRun", Pages.ViewName(result).Split('/')[^1].Replace(".cshtml", ""));
        var asked = Pages.Model<SettlementRunViewModel>(result);
        Assert.Equal((true, "order-77", true), (asked.FollowUp!.NeedsWord, asked.FollowUp.ExternalId, asked.FollowUp.IsSale));
        var page = await RenderRunAsync(setup.Host, step.RunId, result, controller);
        Assert.True(page.Has("#ByWord"));
        Assert.Contains(SettlementDecisions.NeedsWordText, page.TextOf("#RunErrors"));

        var unreadable = Controller(setup.Host);
        Pages.Redirect(await unreadable.StepHappenedByWord(step.RunId, step.Id, seen, "order-77", "25", "24,9", "0.1", "usdc", null), "Run");
        Assert.Contains("Enter the figures as numbers, with a point for decimals.", Pages.StatusText(unreadable));

        var given = Controller(setup.Host);
        Pages.Redirect(await given.StepHappenedByWord(step.RunId, step.Id, seen, "order-77", "25", "24.9", "0.1", "usdc", null), "Run");
        Assert.Contains("The request is settled with the figures you gave.", Pages.StatusText(given));
        var stored = await StepAsync(step.RunId);
        Assert.Equal((SettlementStepState.Done, 24.9m, "USDC"), (stored.State, stored.Received, stored.FeeAsset));
    }

    [Fact]
    public async Task A_sale_whose_balance_went_down_asks_for_the_box_before_it_is_settled_as_not_sent()
    {
        await using var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        var seen = (await RunPageAsync(setup.Host, step.RunId)).Steps.Single().Seen;

        var controller = Controller(setup.Host);
        var result = await controller.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: false, null);
        var asked = Pages.Model<SettlementRunViewModel>(result);
        Assert.Equal((true, false, 25m, 0m), (asked.FollowUp!.NeedsBalanceBox, asked.FollowUp.FailedAtExchange, asked.FollowUp.BalanceBefore, asked.FollowUp.BalanceNow));
        var page = await RenderRunAsync(setup.Host, step.RunId, result, controller);
        Assert.True(page.Has("#BalanceBox"));
        Assert.Contains("The balance is lower than before the request", page.TextOf("#RunErrors"));
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.RunId)).State);

        var decided = Controller(setup.Host);
        Pages.Redirect(await decided.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: true, null), "Run");
        Assert.Contains("The request is settled as not sent.", Pages.StatusText(decided));
        Assert.Equal(SettlementStepState.NotSent, (await StepAsync(step.RunId)).State);
    }

    [Fact]
    public async Task An_open_sale_is_closed_from_the_run_page_after_half_an_hour()
    {
        await using var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(new MoneyScript { SaleState = SpotOrderState.Pending, Sold = 10m });
        await PassAsync(setup);
        var run = await RunAsync();
        var step = await StepAsync(run.Id);
        Assert.False((await RunPageAsync(setup.Host, run.Id)).Steps.Single().CanCloseSale);
        Assert.Equal(SettlementRunState.Running, (await PageAsync(setup.Host)).OpenRuns.Single().State);

        await AgeStepAsync(step.Id, SettlementDecisions.SaleOpenFor + TimeSpan.FromSeconds(1));
        var shown = (await RunPageAsync(setup.Host, run.Id)).Steps.Single();
        Assert.True(shown.CanCloseSale);

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.CloseSale(run.Id, step.Id, shown.Seen, null), "Run");
        Assert.Contains("The order is closed as it was last seen.", Pages.StatusText(controller));
        Assert.Equal((SettlementStepState.Done, 10m), ((await StepAsync(run.Id)).State, (await StepAsync(run.Id)).Sold));
    }

    [Fact]
    public async Task A_transfer_back_that_failed_is_tried_again_from_the_run_page()
    {
        await using var setup = await SetupAsync(tradingWallet: true);
        await PaidAsync(setup, "dep-1", 30m);
        setup.Money.Next(new MoneyScript()).Next(new MoneyScript());
        for (var i = 0; i <= SettlementRuns.TransferBackWaits.Length; i++)
            setup.Money.Next(MoneyScript.Refused);
        await PassAsync(setup);
        for (var i = 0; i < SettlementRuns.TransferBackWaits.Length; i++)
        {
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"State\" = 'Planned'");
            await PassAsync(setup);
        }
        var run = await RunAsync();
        var model = await RunPageAsync(setup.Host, run.Id);
        Assert.True(model.TransferBackOpen, string.Join(" | ", model.Steps.Select(s => $"{s.Kind} {s.State}")));
        Assert.Contains("could not be moved back from the trading wallet", model.Run.Sentence);
        var page = await RenderRunAsync(setup.Host, run.Id);
        Assert.True(page.Has("#TransferBack"));
        Assert.Empty(page.DeadEnds);

        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.RetryTransferBack(run.Id, model.Seen, null), "Run");
        Assert.Contains("The transfer back is planned again.", Pages.StatusText(controller));
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, (await RunAsync()).State);
    }

    // ---- Sentences -----------------------------------------------------------------------------------

    [Fact]
    public void A_ready_run_waits_for_another_request_only_when_another_holder_has_the_account()
    {
        var run = new SettlementRunData
        {
            Id = "run-1", StoreId = Store, AccountId = "a", AccountKey = "k", HoldKey = "k", Asset = "USDT", Amount = 5m,
            State = SettlementRunState.Ready, Kind = SettlementRunKind.Convert, TargetAsset = "USDC", Reason = ""
        };
        var now = DateTimeOffset.UnixEpoch;
        Assert.Equal(SettlementOverview.WaitsToStartText, SettlementOverview.RunSentence(run, [], "Kraken", null, null, now));
        Assert.Equal(SettlementOverview.WaitsToStartText, SettlementOverview.RunSentence(run, [], "Kraken", "run:run-1", null, now));
        Assert.Equal(SettlementOverview.WaitsForHoldText, SettlementOverview.RunSentence(run, [], "Kraken", "run:run-2", null, now));
        run.State = SettlementRunState.Cancelled;
        run.Reason = "The price moved too far.";
        Assert.Equal("Stopped before anything was sent: The price moved too far.", SettlementOverview.RunSentence(run, [], "Kraken", null, null, now));
    }

    // ---- The deposit's page --------------------------------------------------------------------------

    [Fact]
    public async Task A_counted_deposit_shows_what_was_counted_for_settlement()
    {
        await using var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var deposit = await setup.Host.DepositAsync("dep-1");
        Assert.Equal(25m, deposit.SettlementCounted);

        var controller = Pages.Arm(new UIExchangePayDepositsController(setup.Host.Deposits, setup.Host.Accounts, setup.Host.Reader, setup.Host.Invoices,
            setup.Host.Assets, setup.Host.Time, new PlainLocalizer()), Store);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), await controller.Deposit(deposit.Id));
        Assert.Contains("Counted for settlement: 25", page.TextOf("#DepositSettlementCounted"));
    }
}
