using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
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
public sealed partial class SettlementPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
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

    private async Task<Setup> SetupAsync(Action<SettlementSettings>? change = null, bool enabled = true, bool tradingWallet = false,
        RecordingDatabase? recording = null)
    {
        var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<ISettlementPrices>(new Prices());
            // A test that asks what the page read lets every statement go through a database that notes it.
            if (recording is not null)
                services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording);
        });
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
        var result = await host.DepositDecisions.AssignDepositAsync(Store, row.Id, invoiceId);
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
            $"\"BalanceBeforeAt\" = \"BalanceBeforeAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{by.TotalSeconds} seconds' WHERE \"Id\" = '{stepId}'; " +
            // What was credited to the account by now was credited that much longer ago as well.
            $"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = \"CreditedSeenAt\" - interval '{by.TotalSeconds} seconds'");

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
        var books = await MismatchAsync(setup.Host);
        Assert.IsType<ForbidResult>(await controller.NewLedgerPost(books, null));
        var pause = Assert.Single((await PageAsync(setup.Host)).Pauses);
        Assert.Equal(SettlementPauseReason.LedgerMismatch, pause.Reason);
    }

    /// <summary>An open pause of the store that says its books do not add up: what a new ledger ends.</summary>
    private async Task<string> MismatchAsync(TestHost host, string store = Store, string id = "pause-books")
    {
        await using var db = database.CreateContext();
        db.SettlementPauses.Add(new SettlementPauseData
        {
            Id = id, Scope = SettlementPauseData.StoreScope(store), Reason = SettlementPauseReason.LedgerMismatch,
            CreatedAt = host.Now
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task A_new_ledger_is_offered_beside_the_pause_it_ends_and_asks_for_a_typed_word_before_it_is_sent()
    {
        await using var setup = await SetupAsync();
        // Without that pause the page offers nothing of it, and brings no dialog.
        var without = await RenderAsync(setup.Host);
        Assert.Equal((0, 0), (without.Count("#NewLedger"), without.Count("#ConfirmModal")));

        var books = await MismatchAsync(setup.Host);
        var page = await RenderAsync(setup.Host);

        // A link, not a form with one button: it names the pause, opens the dialog and gives the word to type.
        var link = page.Part("#NewLedger");
        Assert.Equal("button", link.Attribute("role"));
        Assert.EndsWith($"/settlement/pauses/{books}/new-ledger", link.Attribute("href"));
        Assert.Equal(("modal", "#ConfirmModal", SettlementPageViewModel.NewLedgerWord),
            (link.Attribute("data-bs-toggle"), link.Attribute("data-bs-target"), link.Attribute("data-confirm-input")));
        Assert.Equal(SettlementPageViewModel.NewLedgerTitle, link.Text);
        Assert.Equal(0, page.Count("form[action$='new-ledger']"));
        // The dialog: the question, the field for the word, and a form whose address the link gives.
        var dialog = page.Part("#ConfirmModal");
        Assert.Equal(SettlementPageViewModel.NewLedgerQuestion, dialog.TextOf("#ConfirmDescription"));
        Assert.Equal(1, dialog.Count("#ConfirmForm[method=post] #ConfirmInput"));
        Assert.Null(dialog.Attribute("#ConfirmForm", "action"));
        Assert.Equal(SettlementPageViewModel.NewLedgerWord, dialog.TextOf("#ConfirmContinue"));
    }

    [Fact]
    public async Task Where_no_script_runs_a_page_asks_before_a_new_ledger_and_only_for_the_pause_it_ends()
    {
        await using var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        var books = await MismatchAsync(setup.Host);
        await MismatchAsync(setup.Host, "another-store", "pause-of-another");
        var controller = Controller(setup.Host);
        Pages.Redirect(await controller.Pause(null), "Settlement");
        var byPerson = (await PageAsync(setup.Host)).Pauses.Single(p => p.Reason == SettlementPauseReason.ByPerson);

        // Asking changes nothing, and a pause a new ledger does not end has no such page.
        var asked = await Controller(setup.Host).NewLedger(books);
        Assert.Equal("Confirm", Pages.ViewName(asked));
        var confirm = Pages.Model<ConfirmModel>(asked);
        Assert.Equal((SettlementPageViewModel.NewLedgerTitle, SettlementPageViewModel.NewLedgerQuestion, SettlementPageViewModel.NewLedgerWord),
            (confirm.Title, confirm.Description, confirm.Action));
        Assert.False(confirm.DescriptionHtml);
        Assert.IsType<NotFoundResult>(await Controller(setup.Host).NewLedger("pause-of-another"));
        Assert.IsType<NotFoundResult>(await Controller(setup.Host).NewLedger(byPerson.Id));
        Assert.IsType<NotFoundResult>(await Controller(setup.Host).NewLedger("no-such-pause"));
        Assert.Equal(25m, Assert.Single((await PageAsync(setup.Host)).Pools).Available);

        // Sent for another pause, nothing is started and the page says why.
        foreach (var other in new[] { "pause-of-another", byPerson.Id, "no-such-pause" })
        {
            var refused = Controller(setup.Host);
            Pages.Redirect(await refused.NewLedgerPost(other, null), "Settlement");
            Assert.Contains(SettlementLedger.NoMismatchPauseText, Pages.StatusText(refused));
        }
        Assert.Equal(25m, Assert.Single((await PageAsync(setup.Host)).Pools).Available);

        // Sent for its own pause, the ledger starts again; sent once more, it does not start a second time.
        var sent = Controller(setup.Host);
        Pages.Redirect(await sent.NewLedgerPost(books, null), "Settlement");
        Assert.Contains("A new ledger was started.", Pages.StatusText(sent));
        var after = await PageAsync(setup.Host);
        Assert.Equal(0m, Assert.Single(after.Pools).Available);
        Assert.DoesNotContain(after.Pauses, p => p.Reason == SettlementPauseReason.LedgerMismatch);
        Assert.IsType<NotFoundResult>(await Controller(setup.Host).NewLedger(books));
        var again = Controller(setup.Host);
        Pages.Redirect(await again.NewLedgerPost(books, null), "Settlement");
        Assert.Contains(SettlementLedger.NoMismatchPauseText, Pages.StatusText(again));
        // One decision of a person: switching settlement on started the first ledger and says so in its own.
        await using var db = database.CreateContext();
        var started = await db.Decisions.AsNoTracking().Where(d => d.Action == SettlementLedger.ResetLedgerAction).Select(d => d.Details).ToListAsync();
        Assert.Single(started, details => details.Contains("by a person", StringComparison.Ordinal));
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

    // ---- A pause of an account that another store's row raised ---------------------------------------

    /// <summary>An open pause of the setup's exchange account, with the detail whoever raised it gave it.</summary>
    private async Task<string> AccountPauseAsync(Setup setup, string id, SettlementPauseReason reason, object detail)
    {
        await using var db = database.CreateContext();
        db.SettlementPauses.Add(new SettlementPauseData
        {
            Id = id, Scope = SettlementPauseData.AccountScope(setup.Account.AccountKey), Reason = reason,
            Detail = Newtonsoft.Json.JsonConvert.SerializeObject(detail), CreatedAt = setup.Host.Now
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Newtonsoft.Json.Linq.JObject> LiftRecordAsync(string store)
    {
        await using var db = database.CreateContext();
        var decision = await db.Decisions.AsNoTracking().Where(d => d.StoreId == store && d.Action == SettlementDecisions.LiftPauseAction)
            .OrderByDescending(d => d.At).FirstAsync();
        return Newtonsoft.Json.Linq.JObject.Parse(decision.Details);
    }

    [Fact]
    public async Task Another_store_on_the_account_sees_its_pause_and_not_the_run_of_the_store_that_raised_it()
    {
        await using var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        var run = await RunAsync();
        // A second store connected the same exchange account.
        const string other = "store-settle-pages-other";
        await setup.Host.AddAccountAsync(other, setup.Account.View.Exchange, uid: setup.Account.Exchange.Uid);
        var overview = setup.Host.Get<SettlementOverview>();
        var decisions = setup.Host.Get<SettlementDecisions>();
        var late = await AccountPauseAsync(setup, "pause-late", SettlementPauseReason.LateResult,
            new { runId = run.Id, stepId = "step-1", clientId = "client-1", state = "Done", externalId = "order-1" });

        // The store whose run it was is pointed to the run. The other store is stopped as well, is told
        // why in the same words, and learns nothing of the run.
        var own = Assert.Single((await overview.ReadPageAsync(Store)).Pauses);
        Assert.Equal((late, run.Id), (own.Id, own.RunId));
        var theirs = Assert.Single((await overview.ReadPageAsync(other)).Pauses);
        Assert.Equal((late, own.Sentence), (theirs.Id, theirs.Sentence));
        Assert.Null(theirs.RunId);
        Assert.Null(theirs.PayoutWithdrawalId);

        // The other store may lift the pause: the account is its own as well. Its record keeps that the
        // pause was another store's and nothing of what that store's run did.
        Assert.True((await decisions.LiftPauseAsync(other, Pages.UserId, late, looked: true)).Written);
        var record = await LiftRecordAsync(other);
        Assert.True((bool)record["ofAnotherStore"]!);
        Assert.Equal(Newtonsoft.Json.Linq.JTokenType.Null, record["detail"]!.Type);
        Assert.DoesNotContain(run.Id, record.ToString());

        // Lifted by the store that raised it, the record keeps the detail as before.
        var again = await AccountPauseAsync(setup, "pause-late-2", SettlementPauseReason.LateResult, new { runId = run.Id, stepId = "step-1" });
        Assert.True((await decisions.LiftPauseAsync(Store, Pages.UserId, again, looked: true)).Written);
        var ownRecord = await LiftRecordAsync(Store);
        Assert.False((bool)ownRecord["ofAnotherStore"]!);
        Assert.Contains(run.Id, (string)ownRecord["detail"]!);
    }

    [Fact]
    public async Task A_pause_whose_row_is_gone_points_nobody_to_it_and_one_that_names_no_row_reads_the_same_for_every_store()
    {
        await using var setup = await SetupAsync();
        const string other = "store-settle-pages-other";
        await setup.Host.AddAccountAsync(other, setup.Account.View.Exchange, uid: setup.Account.Exchange.Uid);
        var overview = setup.Host.Get<SettlementOverview>();
        // Nothing says whose a row was that is no longer there.
        await AccountPauseAsync(setup, "pause-far", SettlementPauseReason.PriceFarOff, new { runId = "a-run-that-is-gone", price = 0.5m });
        // The hourly check reads the account for all its stores and names no row.
        await AccountPauseAsync(setup, "pause-low", SettlementPauseReason.BalanceLowerThanLedger,
            new { asset = "USDT", balance = 20m, claimed = 25m, exchange = setup.Account.View.Exchange });

        foreach (var store in new[] { Store, other })
        {
            var pauses = (await overview.ReadPageAsync(store)).Pauses;
            Assert.Null(pauses.Single(p => p.Id == "pause-far").RunId);
            Assert.Contains("shows 20 USDT, the ledger expects at least 25.", pauses.Single(p => p.Id == "pause-low").Sentence);
        }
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
        Pages.Redirect(await controller.StepHappened(step.RunId, step.Id, shown.Seen, id, false, null), "Run");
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
        var result = await controller.StepHappened(step.RunId, step.Id, seen, "order-77", false, null);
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
        // A lower balance says enough: what was credited since is neither counted nor shown.
        Assert.False(page.Has("#CreditedSince"));
        Assert.False(page.Has("#DepositsUncounted"));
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

    // ---- The ended runs: a page at a time, and narrowed ----------------------------------------------

    private static readonly string[] ListNames = ["account", "kind", "state", "from", "to", "tz", "skip", "count"];

    private static string ListPath => $"/plugins/{Store}/exchangepay/settlement";

    private static DateTimeOffset Day(int day, int hour = 0, int minute = 0) => new(2026, 1, day, hour, minute, 0, TimeSpan.Zero);

    private static async Task<(SettlementPageViewModel Model, RenderedView View)> ListAsync(TestHost host, string? account = null, string? kind = null,
        string? state = null, string? from = null, string? to = null, string? tz = null, int skip = 0, int count = 0)
    {
        var controller = Controller(host);
        var result = await controller.Settlement(account, kind, state, from, to, tz, skip, count);
        return (Pages.Model<SettlementPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
    }

    /// <summary>
    /// Opens what an address the page printed leads to. It has to lead to the ended runs of this page, and
    /// every name in it has to be one the page reads: a filter under another name would be dropped unseen.
    /// </summary>
    private static Task<(SettlementPageViewModel Model, RenderedView View)> OpenAsync(TestHost host, ListAddresses.Address address)
    {
        Assert.Equal(ListPath, address.Path);
        Assert.Equal(SettlementOverview.HistoryFragment, address.Fragment);
        Assert.All(address.Query.Keys, name => Assert.Contains(name, ListNames));
        return ListAsync(host, address.Text("account"), address.Text("kind"), address.Text("state"), address.Text("from"), address.Text("to"),
            address.Text("tz"), address.Number("skip"), address.Number("count"));
    }

    private static Task<(SettlementPageViewModel Model, RenderedView View)> PressAsync(TestHost host, RenderedView view, string link) =>
        OpenAsync(host, ListAddresses.Of(view.Attribute(link, "href")));

    private static string[] Ids(IEnumerable<RunRowViewModel> rows) => rows.Select(r => r.Id).ToArray();

    /// <summary>
    /// Ended runs written as rows, the way years of settling leave them: run number i ended i minutes after
    /// <paramref name="first"/>, so the run with the highest number is the newest.
    /// </summary>
    private async Task<List<SettlementRunData>> EndedRunsAsync(Setup setup, int count, DateTimeOffset first, Action<int, SettlementRunData>? change = null)
    {
        var runs = new List<SettlementRunData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var at = first.AddMinutes(i);
            var run = new SettlementRunData
            {
                Id = $"made-{i:D5}", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey,
                HoldKey = setup.Account.AccountKey, Kind = SettlementRunKind.Convert, Asset = "USDT", TargetAsset = "USDC", PoolId = "pool-made",
                Amount = i, State = SettlementRunState.Cancelled, Reason = "made for this test", CreatedAt = at.AddSeconds(-30), UpdatedAt = at,
                FinishedAt = at
            };
            change?.Invoke(i, run);
            db.SettlementRuns.Add(run);
            runs.Add(run);
        }
        await db.SaveChangesAsync();
        return runs;
    }

    [Fact]
    public async Task The_ended_runs_come_a_page_at_a_time_the_newest_first_and_the_pager_leads_through_all_of_them_and_back()
    {
        await using var setup = await SetupAsync();
        var runs = await EndedRunsAsync(setup, 120, Day(10));
        string[] Newest(int skip, int take) => runs.AsEnumerable().Reverse().Skip(skip).Take(take).Select(r => r.Id).ToArray();

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(Newest(0, 50), Ids(model.History));
        Assert.Equal(50, view.Count("#HistoryTable tbody tr"));
        Assert.Equal((0, 50, 50, 120, false, true), (model.Pager!.Skip, model.Pager.Count, model.Pager.Shown, model.Pager.Total, model.Pager.TotalIsMore, model.Pager.HasNext));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#HistoryRange"));
        Assert.False(view.Has("#HistoryPrev"));
        Assert.Equal($"{ListPath}?skip=50#History", view.Attribute("#HistoryNext", "href"));
        // Only the sizes the list fills are offered, and the one in use is marked.
        Assert.Equal(["50", "100"], view.TextsOf("#HistorySizes a"));
        Assert.Equal("50", view.TextOf("#HistorySizes .active"));
        Assert.Equal(1, view.Count(".switch-time-format"));
        Assert.Empty(view.DeadEnds);

        // Forwards to the last page...
        (model, view) = await PressAsync(setup.Host, view, "#HistoryNext");
        Assert.Equal(Newest(50, 50), Ids(model.History));
        Assert.Equal("51 – 100, Total: 120", view.TextOf("#HistoryRange"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup.Host, view, "#HistoryNext");
        Assert.Equal(Newest(100, 20), Ids(model.History));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#HistoryRange"));
        Assert.False(model.Pager!.HasNext);
        Assert.False(view.Has("#HistoryNext"));
        Assert.Empty(view.DeadEnds);

        // ...and back to the first, whose address names no page at all.
        (model, view) = await PressAsync(setup.Host, view, "#HistoryPrev");
        Assert.Equal(Newest(50, 50), Ids(model.History));
        Assert.Equal($"{ListPath}#History", view.Attribute("#HistoryPrev", "href"));
        (model, view) = await PressAsync(setup.Host, view, "#HistoryPrev");
        Assert.Equal(Newest(0, 50), Ids(model.History));
        Assert.False(view.Has("#HistoryPrev"));
    }

    [Fact]
    public async Task A_page_of_the_ended_runs_has_the_size_the_reader_chose_among_those_the_list_offers()
    {
        await using var setup = await SetupAsync();
        var runs = await EndedRunsAsync(setup, 120, Day(10));
        string[] Newest(int skip, int take) => runs.AsEnumerable().Reverse().Skip(skip).Take(take).Select(r => r.Id).ToArray();

        var (_, first) = await ListAsync(setup.Host);
        var hundred = first.Parts("#HistorySizes a").Single(a => a.Text == "100");
        Assert.Equal($"{ListPath}?count=100#History", hundred.Attribute("href"));
        var (model, view) = await OpenAsync(setup.Host, ListAddresses.Of(hundred.Attribute("href")));
        Assert.Equal(Newest(0, 100), Ids(model.History));
        Assert.Equal("1 – 100, Total: 120", view.TextOf("#HistoryRange"));
        Assert.Equal("100", view.TextOf("#HistorySizes .active"));
        // The size goes along to the next page, back from it, and into the form of the filters.
        Assert.Equal($"{ListPath}?skip=100&count=100#History", view.Attribute("#HistoryNext", "href"));
        Assert.Equal("100", view.Attribute("#HistoryFilter input[name=count]", "value"));
        (model, view) = await PressAsync(setup.Host, view, "#HistoryNext");
        Assert.Equal(Newest(100, 20), Ids(model.History));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#HistoryRange"));
        Assert.Equal($"{ListPath}?count=100#History", view.Attribute("#HistoryPrev", "href"));
        Assert.Empty(view.DeadEnds);

        // A size that holds all of them: one page, and the size stays on offer so that it can be seen.
        (model, view) = await ListAsync(setup.Host, count: 250);
        Assert.Equal(Newest(0, 120), Ids(model.History));
        Assert.Equal("1 – 120, Total: 120", view.TextOf("#HistoryRange"));
        Assert.False(view.Has("#HistoryNext") || view.Has("#HistoryPrev"));
        Assert.Equal(["50", "100", "250"], view.TextsOf("#HistorySizes a"));
        Assert.Equal("250", view.TextOf("#HistorySizes .active"));

        // Changing the size in the middle of the list leaves the reader where they were.
        (_, view) = await ListAsync(setup.Host, skip: 50);
        Assert.Equal($"{ListPath}?skip=50&count=100#History", view.Parts("#HistorySizes a").Single(a => a.Text == "100").Attribute("href"));
        Assert.False(view.Has("#HistoryFilter input[name=count]"));

        // A size the list does not offer is the usual one, and a start before the list is its start.
        foreach (var size in new[] { 7, -1, 51, 100_000 })
        {
            (model, _) = await ListAsync(setup.Host, count: size);
            Assert.Equal((50, 50), (model.Pager!.Count, model.History.Count));
        }
        (model, view) = await ListAsync(setup.Host, skip: -30);
        Assert.Equal(Newest(0, 50), Ids(model.History));
        Assert.False(view.Has("#HistoryPrev"));
    }

    [Fact]
    public async Task A_page_beyond_the_last_ended_run_says_so_and_leads_back_to_the_first()
    {
        await using var setup = await SetupAsync();
        await EndedRunsAsync(setup, 60, Day(10));

        var (model, view) = await ListAsync(setup.Host, skip: 500);
        Assert.Empty(model.History);
        Assert.True(model.Pager!.BeyondEnd);
        Assert.Equal(60, model.Pager.Total);
        Assert.False(view.Has("#HistoryTable") || view.Has("#HistoryEmpty") || view.Has("#NoRuns"));
        Assert.Contains("There is no ended run this far back.", view.TextOf("#HistoryBeyond"));
        Assert.Equal("Total: 60", view.TextOf("#HistoryRange"));
        Assert.Empty(view.DeadEnds);

        (model, view) = await PressAsync(setup.Host, view, "#HistoryBeyond a");
        Assert.Equal(50, model.History.Count);
        Assert.Equal("1 – 50, Total: 60", view.TextOf("#HistoryRange"));

        // The same on a store that has no ended run at all: the reader is not left on an empty page.
        await setup.Host.Database.ResetAsync();
        (model, view) = await ListAsync(setup.Host, skip: 50);
        Assert.Empty(model.History);
        Assert.True(view.Has("#HistoryBeyond"));
        Assert.Equal($"{ListPath}#History", view.Attribute("#HistoryBeyond a", "href"));
    }

    [Fact]
    public async Task A_list_of_ended_runs_longer_than_it_pages_says_so_and_is_not_counted_to_its_end()
    {
        await using var setup = await SetupAsync();
        var reach = ListPagerViewModel.Reach;
        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."SettlementRuns" ("Id","StoreId","AccountId","AccountKey","HoldKey","Kind","Asset","TargetAsset","PoolId","Amount",
                 "ReservedAmount","State","Reason","IsProof","ArrivalState","CreatedAt","UpdatedAt","FinishedAt")
             SELECT 'long-' || lpad(i::text, 6, '0'), '{Store}', '{setup.Account.Id}', '{setup.Account.AccountKey}', 'hold', 'Convert', 'USDT', 'USDC',
                 'pool-long', 1, 0, 'Cancelled', 'made for this test', false, 'None', t, t, t
             FROM (SELECT i, TIMESTAMPTZ '2026-01-01 00:00:00+00' + i * interval '1 minute' AS t FROM generate_series(1, {reach + 120}) i) made
             """);

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal((reach, true, true), (model.Pager!.Total, model.Pager.TotalIsMore, model.Pager.HasNext));
        Assert.Equal($"1 – 50, Total: more than {reach}", view.TextOf("#HistoryRange"));
        Assert.Equal($"long-{reach + 120:D6}", model.History[0].Id);
        Assert.Equal(["50", "100", "250", "500"], view.TextsOf("#HistorySizes a"));
        Assert.True(view.Has("#HistoryNext"));
        Assert.False(view.Has("#HistoryReach"));

        // The last page the list leads to starts as far back as it pages. An address that asks for more
        // is taken as that page, and the page says how to see older runs instead of offering "Next".
        (model, view) = await ListAsync(setup.Host, skip: reach - 50);
        Assert.Equal($"{ListPath}?skip={reach}#History", view.Attribute("#HistoryNext", "href"));
        foreach (var skip in new[] { reach, reach + 50, int.MaxValue })
        {
            (model, view) = await ListAsync(setup.Host, skip: skip);
            Assert.Equal(reach, model.Pager!.Skip);
            Assert.Equal($"long-{120:D6}", model.History[0].Id);
            Assert.Equal(50, model.History.Count);
            Assert.True(model.Pager.AtReach);
            Assert.False(view.Has("#HistoryNext"));
            Assert.Equal($"This list is paged through its newest {reach + 50} rows. Narrow it with the filters to see older ones.", view.TextOf("#HistoryReach"));
            Assert.True(view.Has("#HistoryPrev"));
            Assert.Empty(view.DeadEnds);
        }

        // Narrowed to a day, the same list is short again and counted to its last run.
        (model, view) = await ListAsync(setup.Host, from: "2026-01-01", to: "2026-01-01");
        Assert.Equal((1439, false), (model.Pager!.Total, model.Pager.TotalIsMore));
        Assert.Equal("1 – 50, Total: 1439", view.TextOf("#HistoryRange"));
    }

    /// <summary>Six ended runs on two accounts and three days, of both kinds and every end state; the newest is r6.</summary>
    private async Task<(TestAccount Second, List<SettlementRunData> Runs)> MixedRunsAsync(Setup setup)
    {
        var second = await setup.Host.AddAccountAsync(Store, label: "Second account");
        (bool Second, SettlementRunKind Kind, SettlementRunState State, DateTimeOffset At)[] made =
        [
            (false, SettlementRunKind.Convert, SettlementRunState.Done, Day(10, 10)),
            (false, SettlementRunKind.Forward, SettlementRunState.Done, Day(10, 23, 30)),
            (true, SettlementRunKind.Convert, SettlementRunState.Failed, Day(11, 0, 30)),
            (true, SettlementRunKind.Convert, SettlementRunState.Cancelled, Day(11, 12)),
            (false, SettlementRunKind.Convert, SettlementRunState.Failed, Day(12, 9)),
            (true, SettlementRunKind.Forward, SettlementRunState.Done, Day(12, 20))
        ];
        var runs = await EndedRunsAsync(setup, made.Length, Day(1), (i, run) =>
        {
            var (onSecond, kind, state, at) = made[i - 1];
            run.Id = $"r{i}";
            run.Kind = kind;
            run.State = state;
            run.TargetAsset = kind == SettlementRunKind.Convert ? "USDC" : null;
            run.CreatedAt = at.AddMinutes(-5);
            run.UpdatedAt = at;
            run.FinishedAt = at;
            if (onSecond)
                (run.AccountId, run.AccountKey, run.HoldKey) = (second.Id, second.AccountKey, second.AccountKey);
        });
        return (second, runs);
    }

    [Fact]
    public async Task Each_filter_narrows_the_ended_runs_alone_and_together_with_the_others()
    {
        await using var setup = await SetupAsync();
        var (second, _) = await MixedRunsAsync(setup);
        async Task<string[]> ShownAsync(string? account = null, string? kind = null, string? state = null, string? from = null, string? to = null,
            string? tz = null)
        {
            var (model, view) = await ListAsync(setup.Host, account, kind, state, from, to, tz);
            Assert.Equal(model.History.Count, model.Pager!.Total);
            Assert.Equal(model.History.Count, view.Has("#HistoryTable") ? view.Count("#HistoryTable tbody tr") : 0);
            Assert.Empty(view.DeadEnds);
            return Ids(model.History);
        }

        Assert.Equal(["r6", "r5", "r4", "r3", "r2", "r1"], await ShownAsync());
        // The account, by its id.
        Assert.Equal(["r5", "r2", "r1"], await ShownAsync(account: setup.Account.Id));
        Assert.Equal(["r6", "r4", "r3"], await ShownAsync(account: second.Id));
        // The kind.
        Assert.Equal(["r5", "r4", "r3", "r1"], await ShownAsync(kind: "Convert"));
        Assert.Equal(["r6", "r2"], await ShownAsync(kind: "Forward"));
        // The state the run ended in.
        Assert.Equal(["r6", "r2", "r1"], await ShownAsync(state: "Done"));
        Assert.Equal(["r5", "r3"], await ShownAsync(state: "Failed"));
        Assert.Equal(["r4"], await ShownAsync(state: "Cancelled"));
        // The days it ended on: from the first moment of the first day through the last moment of the last.
        Assert.Equal(["r6", "r5", "r4", "r3"], await ShownAsync(from: "2026-01-11"));
        Assert.Equal(["r4", "r3", "r2", "r1"], await ShownAsync(to: "2026-01-11"));
        Assert.Equal(["r4", "r3"], await ShownAsync(from: "2026-01-11", to: "2026-01-11"));
        Assert.Equal(["r6", "r5", "r4", "r3", "r2", "r1"], await ShownAsync(from: "2026-01-10", to: "2026-01-12"));
        Assert.Equal(["r2", "r1"], await ShownAsync(from: "2026-01-10", to: "2026-01-10"));
        // Together.
        Assert.Equal(["r4", "r3"], await ShownAsync(account: second.Id, kind: "Convert"));
        Assert.Equal(["r3"], await ShownAsync(account: second.Id, kind: "Convert", state: "Failed"));
        Assert.Equal(["r3"], await ShownAsync(account: second.Id, kind: "Convert", state: "Failed", from: "2026-01-11", to: "2026-01-11"));
        Assert.Equal(["r6"], await ShownAsync(kind: "Forward", state: "Done", from: "2026-01-11"));
        Assert.Equal(["r5"], await ShownAsync(account: setup.Account.Id, state: "Failed", from: "2026-01-12", to: "2026-01-12"));
        Assert.Empty(await ShownAsync(account: setup.Account.Id, kind: "Forward", state: "Failed"));
    }

    [Fact]
    public async Task A_day_of_the_filter_is_a_day_of_the_readers_time_zone_and_of_UTC_when_the_browser_named_none()
    {
        await using var setup = await SetupAsync();
        await MixedRunsAsync(setup);

        // r2 ended at 23:30 UTC on the 10th, r3 at 00:30 UTC and r4 at 12:00 UTC on the 11th.
        var (model, view) = await ListAsync(setup.Host, from: "2026-01-11", to: "2026-01-11");
        Assert.Equal(["r4", "r3"], Ids(model.History));
        Assert.Equal(("UTC", false), (model.Filter.Days.TimeZone, model.Filter.Days.TimeZoneGiven));
        // The labels say which zone the days were taken in, and the form sends that zone on.
        Assert.Equal(["UTC", "UTC"], view.TextsOf("#HistoryFilter label span[timezone]"));
        Assert.Equal("UTC", view.Attribute("#HistoryZone", "value"));
        Assert.Equal("Ended, first day (UTC)", view.TextOf("#HistoryFilter label[for=HistoryFrom]"));
        Assert.Equal("Ended, last day (UTC)", view.TextOf("#HistoryFilter label[for=HistoryTo]"));

        // In Tokyo the 11th starts nine hours earlier: r2 is of that day there.
        (model, view) = await ListAsync(setup.Host, from: "2026-01-11", to: "2026-01-11", tz: "Asia/Tokyo");
        Assert.Equal(["r4", "r3", "r2"], Ids(model.History));
        Assert.Equal(new DateTimeOffset(2026, 1, 10, 15, 0, 0, TimeSpan.Zero), model.Filter.Days.Since);
        Assert.Equal(new DateTimeOffset(2026, 1, 11, 15, 0, 0, TimeSpan.Zero), model.Filter.Days.Before);
        Assert.Equal(["Asia/Tokyo", "Asia/Tokyo"], view.TextsOf("#HistoryFilter label span[timezone]"));
        Assert.Equal("Asia/Tokyo", view.Attribute("#HistoryZone", "value"));
        // In New York it starts five hours later: only r4 is of that day there.
        (model, _) = await ListAsync(setup.Host, from: "2026-01-11", to: "2026-01-11", tz: "America/New_York");
        Assert.Equal(["r4"], Ids(model.History));

        // Before a day is chosen the server has taken none in any zone: the label and the field are left
        // empty for BTCPay Server's script, which writes the zone the page shows its times in into both.
        (_, view) = await ListAsync(setup.Host);
        Assert.Equal(["", ""], view.TextsOf("#HistoryFilter label span[timezone]"));
        Assert.Equal("", view.Attribute("#HistoryZone", "value"));
        Assert.NotNull(view.Attribute("#HistoryZone", "timezone"));
        Assert.Equal("hidden", view.Attribute("#HistoryZone", "type"));

        // A zone the server does not know is no zone: the days are days of UTC, and the page says so.
        (model, view) = await ListAsync(setup.Host, from: "2026-01-11", to: "2026-01-11", tz: "Mars/Olympus_Mons");
        Assert.Equal(["r4", "r3"], Ids(model.History));
        Assert.Equal(["UTC", "UTC"], view.TextsOf("#HistoryFilter label span[timezone]"));
        Assert.DoesNotContain("Mars", view.Html);

        // Where the clocks go forward at midnight the day starts at the first time that exists: in Cairo
        // 24 April 2026 began at 01:00, which is 22:00 UTC of the day before.
        var cairo = DayRangeViewModel.Read("2026-04-24", "2026-04-24", "Africa/Cairo");
        Assert.Equal(new DateTimeOffset(2026, 4, 23, 22, 0, 0, TimeSpan.Zero), cairo.Since);
        Assert.Equal(new DateTimeOffset(2026, 4, 24, 21, 0, 0, TimeSpan.Zero), cairo.Before);
    }

    [Fact]
    public async Task The_links_and_the_form_of_the_ended_runs_carry_the_filters_and_a_changed_filter_starts_at_the_first_page()
    {
        await using var setup = await SetupAsync();
        // 130 runs, one a minute from 00:01 on the 10th; every third one failed, the others were stopped.
        var runs = await EndedRunsAsync(setup, 130, Day(10), (i, run) => run.State = i % 3 == 0 ? SettlementRunState.Failed : SettlementRunState.Cancelled);
        var stopped = runs.Where(r => r.State == SettlementRunState.Cancelled).Select(r => r.Id).Reverse().ToArray();
        Assert.Equal(87, stopped.Length);

        var (model, view) = await ListAsync(setup.Host, account: setup.Account.Id, kind: "Convert", state: "Cancelled", from: "2026-01-10",
            to: "2026-01-10", tz: "Europe/Istanbul");
        Assert.Equal(stopped.Take(50), Ids(model.History));
        Assert.Equal("1 – 50, Total: 87", view.TextOf("#HistoryRange"));
        var next = ListAddresses.Of(view.Attribute("#HistoryNext", "href"));
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["account"] = setup.Account.Id, ["kind"] = "Convert", ["state"] = "Cancelled", ["from"] = "2026-01-10", ["to"] = "2026-01-10",
                ["tz"] = "Europe/Istanbul", ["skip"] = "50"
            },
            next.Query);

        // The next page is the rest of the same narrowed list, and "Prev" leads back into it.
        (model, view) = await OpenAsync(setup.Host, next);
        Assert.Equal(stopped.Skip(50), Ids(model.History));
        Assert.Equal("51 – 87, Total: 87", view.TextOf("#HistoryRange"));
        Assert.Equal((setup.Account.Id, SettlementRunKind.Convert, SettlementRunState.Cancelled), (model.Filter.Account, model.Filter.Kind, model.Filter.State));
        var prev = ListAddresses.Of(view.Attribute("#HistoryPrev", "href"));
        Assert.Equal(next.Query.Where(pair => pair.Key != "skip").OrderBy(pair => pair.Key), prev.Query.OrderBy(pair => pair.Key));
        // So does every size, from the place the reader is at.
        Assert.All(view.Parts("#HistorySizes a"), size =>
        {
            var address = ListAddresses.Of(size.Attribute("href"));
            Assert.Equal(("Cancelled", "Europe/Istanbul", 50), (address.Text("state"), address.Text("tz"), address.Number("skip")));
        });

        // The form shows what the list is narrowed to...
        var form = view.Part("#HistoryFilter");
        Assert.Equal(setup.Account.View.Label, form.TextOf("#HistoryAccount option[selected]"));
        Assert.Equal("Sales", form.TextOf("#HistoryKind option[selected]"));
        Assert.Equal("Stopped", form.TextOf("#HistoryState option[selected]"));
        Assert.Equal(("2026-01-10", "2026-01-10"), (form.Attribute("#HistoryFrom", "value"), form.Attribute("#HistoryTo", "value")));
        Assert.Equal(["Every state", "Done", "Failed", "Stopped"], form.TextsOf("#HistoryState option"));
        Assert.Equal(["Sales and transfers", "Sales", "Transfers to the main account"], form.TextsOf("#HistoryKind option"));
        // ...sent as it is, it asks for the same list from its first page: it has no field for the page.
        var same = ListAddresses.Sent(form);
        Assert.Equal(prev.Query.OrderBy(pair => pair.Key), same.Query.OrderBy(pair => pair.Key));
        // Sent with another state, it shows that state's first page and keeps every other filter.
        (model, view) = await OpenAsync(setup.Host, ListAddresses.Sent(form, ("state", "Failed")));
        Assert.Equal(0, model.Pager!.Skip);
        Assert.Equal(runs.Where(r => r.State == SettlementRunState.Failed).Select(r => r.Id).Reverse(), Ids(model.History));
        Assert.Equal("Failed", view.TextOf("#HistoryState option[selected]"));
        Assert.Equal(setup.Account.View.Label, view.TextOf("#HistoryAccount option[selected]"));
        Assert.Empty(view.DeadEnds);

        // "Clear filters" drops them all and keeps the size of the page.
        (model, view) = await ListAsync(setup.Host, state: "Cancelled", count: 100);
        Assert.Equal($"{ListPath}?count=100#History", view.Attribute("#HistoryClear", "href"));
        (model, view) = await PressAsync(setup.Host, view, "#HistoryClear");
        Assert.False(model.Filter.Asked);
        Assert.Equal(100, model.History.Count);
        Assert.Equal("1 – 100, Total: 130", view.TextOf("#HistoryRange"));
        Assert.False(view.Has("#HistoryClear"));
        Assert.False(view.Has("#HistoryFilter option[selected]"));
    }

    [Fact]
    public async Task What_the_address_asks_for_and_cannot_be_read_narrows_nothing_and_a_day_that_is_none_is_told_beside_its_field()
    {
        await using var setup = await SetupAsync();
        await MixedRunsAsync(setup);
        string[] all = ["r6", "r5", "r4", "r3", "r2", "r1"];

        // An account of another store or of none, a kind and a state there are none of, a state no run
        // ends in, and whatever else an address can be made to say: the list is the whole list.
        foreach (var (account, kind, state) in new (string?, string?, string?)[]
                 {
                     ("no-such-account", null, null), ("' OR 1=1 --", null, null), (new string('a', 5000), null, null),
                     (null, "Sale", null), (null, "convert", null), (null, "7", null), (null, "<script>", null),
                     (null, null, "Running"), (null, null, "NeedsPerson"), (null, null, "done"), (null, null, " "),
                     (null, null, "Done,Failed"), (null, "Convert,Forward", null),
                     ("\0", "Convert\0", "Done\0"), ("\ud83d", "\ud83d", "\ud83d"),
                     ("", "", "")
                 })
        {
            var (model, view) = await ListAsync(setup.Host, account, kind, state);
            Assert.Equal(all, Ids(model.History));
            Assert.False(model.Filter.Active);
            Assert.False(view.Has("#HistoryFilter option[selected]"));
            Assert.DoesNotContain("<script>", view.Html);
            Assert.Empty(view.DeadEnds);
        }
        // A kind and a state are read by their names: the number one of them is kept under is not one.
        for (var number = -1; number <= 12; number++)
        {
            var (model, _) = await ListAsync(setup.Host, kind: number.ToString(), state: number.ToString());
            Assert.Equal(all, Ids(model.History));
            Assert.False(model.Filter.Active);
        }

        // A first day that is no day narrows nothing; the last day still does. The field keeps what was
        // typed and says what is wrong with it.
        var (wrong, page) = await ListAsync(setup.Host, from: "yesterday", to: "2026-01-11", count: 100);
        Assert.Equal(["r4", "r3", "r2", "r1"], Ids(wrong.History));
        Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#HistoryFromError"));
        Assert.Equal("yesterday", page.Attribute("#HistoryFrom", "value"));
        Assert.Contains("is-invalid", page.Attribute("#HistoryFrom", "class"));
        Assert.False(page.Has("#HistoryToError"));
        // A link to another page does not carry what could not be read.
        Assert.Equal(["50", "100"], page.TextsOf("#HistorySizes a"));
        Assert.Equal($"{ListPath}?to=2026-01-11#History", page.Parts("#HistorySizes a").First().Attribute("href"));
        Assert.True(page.Has("#HistoryClear"));

        foreach (var day in new[] { "2026-02-30", "11.01.2026", "2026-1-11", "20260111", "2026-01-11T00:00", "0000-00-00", "99999-01-01", new string('9', 400) })
        {
            (wrong, page) = await ListAsync(setup.Host, from: day, to: day);
            Assert.Equal(all, Ids(wrong.History));
            Assert.False(wrong.Filter.Active);
            Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#HistoryFromError"));
            Assert.Equal(DayRangeViewModel.NotADayText, page.TextOf("#HistoryToError"));
            Assert.True(page.Attribute("#HistoryFrom", "value")!.Length <= 32);
        }

        (wrong, page) = await ListAsync(setup.Host, from: "2026-01-11\0", to: "\0", tz: "Asia/Tokyo\0");
        Assert.Equal(all, Ids(wrong.History));
        Assert.Equal("UTC", wrong.Filter.Days.TimeZone);

        // A last day before the first one narrows by the first day only, and says so.
        (wrong, page) = await ListAsync(setup.Host, from: "2026-01-12", to: "2026-01-10");
        Assert.Equal(["r6", "r5"], Ids(wrong.History));
        Assert.Equal(DayRangeViewModel.BeforeFirstDayText, page.TextOf("#HistoryToError"));
        Assert.False(page.Has("#HistoryFromError"));

        // The first and the last day a date can name, in zones far from UTC, are days like any other.
        foreach (var zone in new[] { "Pacific/Kiritimati", "Pacific/Pago_Pago", "UTC", "" })
        {
            (wrong, page) = await ListAsync(setup.Host, from: "0001-01-01", to: "9999-12-31", tz: zone);
            Assert.Equal(all, Ids(wrong.History));
            Assert.False(page.Has("#HistoryFromError") || page.Has("#HistoryToError"));
        }
    }

    [Fact]
    public async Task Filters_that_no_ended_run_matches_say_so_and_offer_to_clear_them()
    {
        await using var setup = await SetupAsync();
        await MixedRunsAsync(setup);

        var (model, view) = await ListAsync(setup.Host, kind: "Forward", state: "Failed", count: 100);
        Assert.Empty(model.History);
        Assert.Equal(0, model.Pager!.Total);
        Assert.False(view.Has("#HistoryTable") || view.Has("#NoRuns") || view.Has("#HistoryBeyond") || view.Has("#HistoryPager a[rel]"));
        Assert.Contains("No ended run matches these filters.", view.TextOf("#HistoryEmpty"));
        // The form is still there with what was chosen, so one filter can be changed instead of all dropped.
        Assert.Equal("Failed", view.TextOf("#HistoryState option[selected]"));
        Assert.Equal($"{ListPath}?count=100#History", view.Attribute("#HistoryEmpty a", "href"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup.Host, view, "#HistoryEmpty a");
        Assert.Equal(6, model.History.Count);
        Assert.False(view.Has("#HistoryEmpty"));

        // The same on a later page of a narrowed list that has no run at all.
        (model, view) = await ListAsync(setup.Host, kind: "Forward", state: "Failed", skip: 50);
        Assert.True(view.Has("#HistoryEmpty"));
        Assert.False(view.Has("#HistoryBeyond"));

        // A store without any run says that, and shows no filter over nothing.
        await setup.Host.Database.ResetAsync();
        (model, view) = await ListAsync(setup.Host);
        Assert.True(view.Has("#NoRuns"));
        Assert.False(view.Has("#History") || view.Has("#HistoryFilter"));
        // Unless a filter is in the address: then the reader sees what they asked for and how to drop it.
        (model, view) = await ListAsync(setup.Host, state: "Done");
        Assert.False(view.Has("#NoRuns"));
        Assert.True(view.Has("#HistoryEmpty") && view.Has("#HistoryFilter"));
    }

    /// <summary>
    /// A transfer that left and was not seen at the main account, written as rows: the address it went to,
    /// the run, and the withdrawal that is done.
    /// </summary>
    private async Task<SettlementRunData> AwaitedTransferAsync(Setup setup, DateTimeOffset endedAt, ArrivalState arrival)
    {
        await using var db = database.CreateContext();
        db.SettlementDestinations.Add(new SettlementDestinationData
        {
            Id = "dest-1", StoreId = Store, MainAccountId = "main-gone", MainAccountKey = "main-key", Asset = "USDT", NetworkId = "tron", Chain = "TRX",
            Address = "TAddressOfTheMainAccount", ReadAt = endedAt.AddDays(-1), ConfirmedAt = endedAt.AddDays(-1), ConfirmedBy = Pages.UserId,
            ProvenAt = endedAt.AddDays(-1)
        });
        var run = new SettlementRunData
        {
            Id = "awaited-1", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey, HoldKey = setup.Account.AccountKey,
            Kind = SettlementRunKind.Forward, Asset = "USDT", PoolId = "pool-made", Amount = 40m, ReservedAmount = 41m, State = SettlementRunState.Done,
            DestinationId = "dest-1", ArrivalState = arrival, ExpectedArrival = 40m, CreatedAt = endedAt.AddMinutes(-2), UpdatedAt = endedAt,
            FinishedAt = endedAt
        };
        db.SettlementRuns.Add(run);
        db.SettlementSteps.Add(new SettlementStepData
        {
            Id = "awaited-step", RunId = run.Id, Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = "awaited-client", Asset = "USDT", Amount = 40m,
            State = SettlementStepState.Done, RequestedAt = endedAt.AddMinutes(-1), AnsweredAt = endedAt, NetworkId = "tron", Chain = "TRX"
        });
        await db.SaveChangesAsync();
        return run;
    }

    [Fact]
    public async Task A_transfer_to_the_main_account_links_to_its_transaction_and_a_move_inside_the_exchange_does_not()
    {
        const string txId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";
        const string link = "a.exchangepay-tx-link";
        await using var setup = await SetupAsync();
        var run = await AwaitedTransferAsync(setup, Day(5), ArrivalState.Arrived);
        await using (var db = database.CreateContext())
        {
            // What left for the main account is a transaction of the network it left on.
            (await db.SettlementSteps.SingleAsync(s => s.Id == "awaited-step")).TxId = txId;
            // A move between the account's own wallets has an id too, which is no network's.
            db.SettlementSteps.Add(new SettlementStepData
            {
                Id = "inside-step", RunId = run.Id, Seq = 0, Kind = SettlementStepKind.TransferToFunding, ClientId = "inside-client", Asset = "USDT",
                Amount = 40m, State = SettlementStepState.Done, RequestedAt = Day(5).AddMinutes(-2), AnsweredAt = Day(5).AddMinutes(-2), TxId = txId
            });
            await db.SaveChangesAsync();
        }

        var model = await RunPageAsync(setup.Host, run.Id);
        Assert.Equal([(SettlementStepKind.TransferToFunding, null), (SettlementStepKind.Withdraw, "https://tronscan.org/#/transaction/" + txId)],
            model.Steps.Select(s => (s.Kind, s.TxLink)));
        var view = await RenderRunAsync(setup.Host, run.Id);
        var shown = Assert.Single(view.Parts(link));
        Assert.Equal(("https://tronscan.org/#/transaction/" + txId, "_blank", "noreferrer noopener", "Open in the block explorer"),
            (shown.Attribute("href"), shown.Attribute("target"), shown.Attribute("rel"), shown.Text));

        // The store's owner names the network and gives it another explorer: the page follows.
        Assert.Empty(await setup.Host.Settings.ChangeNamesAsync(Store, n =>
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}" }));

        model = await RunPageAsync(setup.Host, run.Id);
        Assert.Equal("My Tron", model.Network);
        Assert.Equal("https://explorer.example/tx/" + txId, model.Steps.Single(s => s.Kind == SettlementStepKind.Withdraw).TxLink);
        view = await RenderRunAsync(setup.Host, run.Id);
        Assert.Equal("https://explorer.example/tx/" + txId, view.Attribute(link, "href"));
        Assert.DoesNotContain("tronscan", view.Html);

        // An id that is the exchange's own word for the transfer has no page anywhere.
        await using (var db = database.CreateContext())
        {
            (await db.SettlementSteps.SingleAsync(s => s.Id == "awaited-step")).TxId = "Internal transfer 42";
            await db.SaveChangesAsync();
        }
        view = await RenderRunAsync(setup.Host, run.Id);
        Assert.False(view.Has(link));
        Assert.Contains("Internal transfer 42", view.Text);
    }

    [Fact]
    public async Task A_transfer_whose_arrival_is_awaited_stays_in_its_own_place_on_every_page_and_under_every_filter()
    {
        await using var setup = await SetupAsync();
        // It ended before every one of the 70 runs of the list: no page of them would reach it.
        var awaited = await AwaitedTransferAsync(setup, Day(5), ArrivalState.Overdue);
        await EndedRunsAsync(setup, 70, Day(10));

        foreach (var (kind, state, from, skip) in new (string?, string?, string?, int)[]
                 {
                     (null, null, null, 0), (null, null, null, 50), (null, null, null, 500), ("Convert", null, null, 0), (null, "Failed", null, 0),
                     (null, null, "2026-01-10", 50), ("Convert", "Cancelled", "2026-01-10", 0), ("Forward", "Failed", "2026-02-01", 0)
                 })
        {
            var (model, view) = await ListAsync(setup.Host, kind: kind, state: state, from: from, skip: skip);
            var line = Assert.Single(model.AwaitedRuns);
            Assert.Equal((awaited.Id, true, "Sent 40 USDT."), (line.Id, line.CanConfirmArrival, line.Sentence));
            Assert.StartsWith("Sent 2026-01-04 23:59 UTC, not seen at the main account.", line.ArrivalSentence);
            // It is not among the ended runs, on no page of them, and they are counted without it.
            Assert.DoesNotContain(model.History, r => r.Id == awaited.Id);
            Assert.True(model.Pager!.Total is 70 or 0);
            // It is still asked about, and still decided from its line.
            var asked = Assert.Single(model.NeedsYou, n => n.Kind == NeedsYouKind.Arrival);
            Assert.Equal(awaited.Id, asked.RunId);
            Assert.True(view.Has($"#Arrived-{awaited.Id}"));

            Assert.Equal("Sent, arrival awaited", view.TextOf("#Awaited h4"));
            Assert.Equal(1, view.Count("#AwaitedRuns tbody tr"));
            Assert.Equal($"{ListPath}/runs/{awaited.Id}", view.Attribute("#AwaitedRuns tbody a", "href"));
            Assert.Contains("not seen at the main account", view.TextOf("#AwaitedRuns"));
            Assert.False(view.Has("#History #AwaitedRuns"));
            Assert.False(view.Has("#NoRuns"));
            // Its table comes first here, so it carries the page's one switch between dates and "how long ago".
            Assert.Equal(1, view.Count(".switch-time-format"));
            Assert.Equal(1, view.Count("#AwaitedRuns thead .switch-time-format"));
            Assert.Empty(view.DeadEnds);
        }

        // Once it was seen at the main account it is an ended run like the others, at the place of its end.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"ArrivalState\" = 'Arrived', \"ArrivedAt\" = now() WHERE \"Id\" = '{awaited.Id}'");
        var (arrived, page) = await ListAsync(setup.Host, skip: 50);
        Assert.Empty(arrived.AwaitedRuns);
        Assert.False(page.Has("#Awaited"));
        Assert.Equal(awaited.Id, arrived.History[^1].Id);
        Assert.Equal(71, arrived.Pager!.Total);
        Assert.DoesNotContain(arrived.NeedsYou, n => n.Kind == NeedsYouKind.Arrival);
        Assert.NotNull(Assert.Single(arrived.Destinations).LastArrivalAt);
    }

    [Fact]
    public async Task The_steps_and_the_decisions_are_read_for_the_runs_the_page_shows_and_for_no_others()
    {
        var recording = new RecordingDatabase(database);
        await using var setup = await SetupAsync(recording: recording);
        var awaited = await AwaitedTransferAsync(setup, Day(5), ArrivalState.Waiting);
        // 120 sales that are done, each with its sale and with the decision of the person who ended it.
        var runs = await EndedRunsAsync(setup, 120, Day(10), (_, run) => run.State = SettlementRunState.Done);
        await using (var db = database.CreateContext())
        {
            foreach (var run in runs)
            {
                db.SettlementSteps.Add(new SettlementStepData
                {
                    Id = "step-" + run.Id, RunId = run.Id, Seq = 1, Kind = SettlementStepKind.Sell, ClientId = "client-" + run.Id, Asset = "USDT",
                    Amount = run.Amount, Market = "USDT/USDC", State = SettlementStepState.Done, Sold = run.Amount, Received = run.Amount * 2,
                    RequestedAt = run.CreatedAt, AnsweredAt = run.FinishedAt
                });
                db.Decisions.Add(new DecisionData
                {
                    Id = "decision-" + run.Id, StoreId = Store, UserId = Pages.UserId, At = run.FinishedAt!.Value,
                    Action = SettlementDecisions.StepHappenedAction, RunId = run.Id
                });
            }
            await db.SaveChangesAsync();
        }

        recording.Clear();
        var (model, _) = await ListAsync(setup.Host, skip: 50);
        var sent = recording.Sent;
        var shown = Ids(model.History);
        Assert.Equal(runs.AsEnumerable().Reverse().Skip(50).Take(50).Select(r => r.Id), shown);
        // What a shown run says comes from its own step and its own decision.
        Assert.Equal("Sold 70 USDT for 140 USDC. By owner@example.com's decision.", model.History[0].Sentence);

        static string[] IdsSent(SentStatement statement) =>
            Assert.Single(statement.Parameters.Select(p => p.Value).OfType<IEnumerable<string>>()).ToArray();
        string[] expected = [.. shown, awaited.Id];
        var steps = Assert.Single(sent, s => s.Text.Contains("\"SettlementSteps\""));
        Assert.Equal(expected.Order(StringComparer.Ordinal), IdsSent(steps).Order(StringComparer.Ordinal));
        var decisions = Assert.Single(sent, s => s.Text.Contains("\"ExchangePayDecisions\""));
        Assert.Equal(expected.Order(StringComparer.Ordinal), IdsSent(decisions).Order(StringComparer.Ordinal));
        // And the runs themselves are asked for as one page: a start, and one row more than the page holds.
        var page = Assert.Single(sent, s => s.Text.Contains("\"SettlementRuns\"") && s.Text.Contains("OFFSET"));
        Assert.Contains("LIMIT", page.Text);
        Assert.Contains(page.Parameters, p => Equals(p.Value, 50));
        Assert.Contains(page.Parameters, p => Equals(p.Value, 51));
        // The list goes on, so it is counted, and no further than it pages.
        var count = Assert.Single(sent, s => s.Text.Contains("\"SettlementRuns\"") && s.Text.Contains("count(*)"));
        Assert.Contains(count.Parameters, p => Equals(p.Value, ListPagerViewModel.Reach + 1));

        // The last page ends the list: what it shows says how long the list is, and nothing is counted.
        recording.Clear();
        (model, _) = await ListAsync(setup.Host, skip: 100);
        Assert.Equal((20, 120, false), (model.History.Count, model.Pager!.Total, model.Pager.HasNext));
        Assert.DoesNotContain(recording.Sent, s => s.Text.Contains("\"SettlementRuns\"") && s.Text.Contains("count(*)"));
    }

    [Fact]
    public async Task The_rest_of_the_page_is_the_same_whatever_the_ended_runs_are_narrowed_to_and_its_forms_post_to_addresses_without_filters()
    {
        await using var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        await EndedRunsAsync(setup, 60, Day(10));
        Pages.Redirect(await Controller(setup.Host).Pause(null), "Settlement");

        var (plain, plainView) = await ListAsync(setup.Host);
        var (narrowed, narrowedView) = await ListAsync(setup.Host, account: setup.Account.Id, kind: "Convert", state: "Failed", from: "2026-01-10",
            to: "2026-01-11", tz: "Asia/Tokyo", skip: 50, count: 100);
        Assert.Equal(60, plain.Pager!.Total);
        Assert.Empty(narrowed.History);

        Assert.Equal(plain.Pools.Select(p => (p.Id, p.Available, p.Reserved, p.Note)), narrowed.Pools.Select(p => (p.Id, p.Available, p.Reserved, p.Note)));
        Assert.Equal(plain.Pauses.Select(p => (p.Id, p.Sentence)), narrowed.Pauses.Select(p => (p.Id, p.Sentence)));
        Assert.Equal(plain.NeedsYou.Select(n => (n.Kind, n.Sentence)), narrowed.NeedsYou.Select(n => (n.Kind, n.Sentence)));
        Assert.Equal((plain.Enabled, plain.PausedByPerson, plain.NotFinalDeposits), (narrowed.Enabled, narrowed.PausedByPerson, narrowed.NotFinalDeposits));
        foreach (var part in new[] { "#SettlementOn", "#Pauses", "#PoolsTable", ".sticky-header" })
            Assert.Equal(plainView.TextOf(part), narrowedView.TextOf(part));

        // Every form that decides something posts to the address it always posted to: the filters and the
        // page are not a part of a decision, and the page it leads back to is the page without them.
        string[] Posts(RenderedView view) => view.Parts("form[method=post]").Select(f => f.Attribute("action")!).ToArray();
        Assert.NotEmpty(Posts(plainView));
        Assert.Equal(Posts(plainView), Posts(narrowedView));
        Assert.All(Posts(narrowedView), action => Assert.DoesNotContain("?", action));
        var back = Pages.Redirect(await Controller(setup.Host).Resume(null), "Settlement");
        Assert.Equal(["storeId"], back.RouteValues!.Keys);
        Assert.Empty(narrowedView.DeadEnds);
    }

    // ---- The deposit's page --------------------------------------------------------------------------

    [Fact]
    public async Task A_counted_deposit_shows_what_was_counted_for_settlement()
    {
        await using var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var deposit = await setup.Host.DepositAsync("dep-1");
        Assert.Equal(25m, deposit.SettlementCounted);

        var controller = Pages.Arm(new UIExchangePayDepositsController(setup.Host.DepositQueries, setup.Host.DepositDecisions, setup.Host.Accounts, setup.Host.Reader, setup.Host.Invoices,
            setup.Host.Assets, setup.Host.Time, setup.Host.Names, new PlainLocalizer()), Store);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), await controller.Deposit(deposit.Id));
        Assert.Contains("Counted for settlement: 25", page.TextOf("#DepositSettlementCounted"));
    }
}
