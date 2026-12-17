using System.Globalization;
using System.Text.RegularExpressions;
using BTCPayServer.Client;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Reporting;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Settlement runs, their steps and the withdrawals that pay payouts are kept for good, so the three
/// tables only grow. What is asked of them without anybody asking, every few seconds by the worker and
/// every hour by the checks, and what is asked before money is sent, must therefore not cost more the
/// longer a server has run. These tests put years of ended work under a store that is in the middle of
/// its own, let each part of the plugin that asks about the three tables do its work once, and ask
/// PostgreSQL how it runs every statement that was sent: none may go through a whole table, and each
/// question is answered by the index that was made for it.
/// </summary>
public sealed class MoneyQueryPlanTests(MoneyQueryPlanTests.Database database) : IClassFixture<MoneyQueryPlanTests.Database>
{
    /// <summary>The database of this class, and the plans once they were worked out: every test asks about the same pass.</summary>
    public sealed class Database : TestDatabase
    {
        internal Task<Recorded>? Recorded { get; set; }
    }

    /// <summary>How PostgreSQL runs what each part of the plugin sent, by the part's name.</summary>
    internal sealed record Recorded(IReadOnlyDictionary<string, IReadOnlyList<QueryPlan>> Parts)
    {
        public IReadOnlyList<QueryPlan> this[string part] => Parts[part];
        public IEnumerable<QueryPlan> All => Parts.Values.SelectMany(plans => plans);
    }

    private sealed class Prices : ISettlementPrices
    {
        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(1m);

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>([]);
    }

    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string Store = "store-plans";
    /// <summary>A store of the history that is at rest: nothing of it is open.</summary>
    private const string QuietStore = "history-store1";
    /// <summary>A store that never paid a payout: the pages ask about it as about any other.</summary>
    private const string NewStore = "store-without-any";
    private const string User = "user-plans";
    private const string TronAddress = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string Destination = "tron:" + TronAddress;
    /// <summary>Enough that going through a table costs far more than looking up a few rows of it.</summary>
    private const int History = 40_000;
    private static readonly string[] Tables = ["PayoutWithdrawals", "SettlementRuns", "SettlementSteps"];
    /// <summary>What the page of the runs reads beside them and what is kept for good as well: replaced addresses, decisions, lifted pauses.</summary>
    private static readonly string[] KeptBesideRuns = ["SettlementDestinations", "ExchangePayDecisions", "SettlementPauses"];

    // The parts of the plugin that were let to work, by what they are.
    private const string Send = "a press on Send for a payout";
    private const string Pass = "two passes of the worker";
    private const string OthersAtWork = "the worker's look for work while an account is at work";
    private const string BalanceCheck = "the check of an account's balance against the ledger";
    private const string LateLookups = "the late lookups of an account";
    private const string IdTaken = "the question whether an id is another request's";
    private const string DepositRead = "a read of an account's deposits";
    private const string AccountChecks = "the checks before an account is removed and after its key changed";
    private const string LedgerReset = "the start of a new ledger";
    private const string Destinations = "the question which destinations a transfer is on its way to";
    private const string Plan = "the plan of a pool";
    private const string PayoutPagesPart = "the pages of the payout withdrawals";
    private const string NewStorePages = "the page of the payout withdrawals of a store that has none";
    private const string SettlementPagesPart = "the pages of the settlement runs";
    private const string ReportsPart = "the reports of a week long ago";
    private const string DashboardPart = "the numbers on the store's dashboard";

    private static string Flat(QueryPlan plan) => Regex.Replace(plan.Statement.Text, @"\s+", " ").Trim();

    /// <summary>The statements one part sent that hold every one of the pieces of text. There is at least one.</summary>
    private static QueryPlan[] Asked(Recorded recorded, string part, params string[] pieces)
    {
        var asked = recorded[part].Where(plan => pieces.All(piece => Flat(plan).Contains(piece, StringComparison.Ordinal))).ToArray();
        Assert.True(asked.Length > 0, $"Nothing of {part} holds {string.Join(" and ", pieces)}.");
        return asked;
    }

    /// <summary>Each of the statements is answered through the index, and goes through none of the three tables.</summary>
    private static void AnsweredBy(string index, params QueryPlan[][] asked) => AnsweredByOneOf([index], asked);

    /// <summary>
    /// The same where more than one index holds just the rows that are asked for: which of them
    /// PostgreSQL takes then turns on a fraction of its estimate, and each is as good as the other.
    /// </summary>
    private static void AnsweredByOneOf(string[] indexes, params QueryPlan[][] asked) =>
        Assert.All(asked.SelectMany(plans => plans), plan =>
        {
            Assert.True(indexes.Any(plan.Uses), string.Join(" or ", indexes) + Environment.NewLine + plan);
            Assert.All(Tables, table => Assert.False(plan.ReadsAllOf(table), plan.ToString()));
        });

    /// <summary>
    /// The one question that may go through the table: whether a store has any payout withdrawal at all.
    /// For a store that holds a good part of the rows PostgreSQL starts at the table's first row and
    /// stops at the first of the store's, which is a handful of rows in; it reads an index for a store
    /// that holds few or none, and the test below asks for that.
    /// </summary>
    private static bool AsksWhetherTheStoreHasAny(QueryPlan plan) =>
        Flat(plan) == $"SELECT EXISTS ( SELECT 1 FROM \"{S}\".\"PayoutWithdrawals\" AS p WHERE p.\"StoreId\" = @storeId)";

    [Fact]
    public async Task Nothing_the_plugin_asks_about_runs_steps_and_payout_withdrawals_goes_through_a_whole_table()
    {
        var recorded = await RecordedAsync();
        string[] parts =
        [
            Send, Pass, OthersAtWork, BalanceCheck, LateLookups, IdTaken, DepositRead, AccountChecks, LedgerReset, Destinations, Plan,
            PayoutPagesPart, NewStorePages, SettlementPagesPart, ReportsPart, DashboardPart
        ];
        Assert.Equal(parts.Order(StringComparer.Ordinal), recorded.Parts.Keys.Order(StringComparer.Ordinal));
        // Every part asked about at least one of the three tables: a part that sent nothing shows nothing.
        Assert.All(parts, part => Assert.Contains(recorded[part], plan => Tables.Any(plan.Touches)));

        var allowed = 0;
        foreach (var plan in recorded.All)
        {
            if (AsksWhetherTheStoreHasAny(plan) && Equals(plan.Statement.Parameters.Single().Value, Store))
            {
                allowed++;
                continue;
            }
            Assert.All(Tables, table => Assert.False(plan.ReadsAllOf(table), plan.ToString()));
        }
        Assert.True(allowed > 0);
        // The same question about a store that has none is answered from an index.
        var none = Assert.Single(recorded[NewStorePages], AsksWhetherTheStoreHasAny);
        Assert.Equal(NewStore, none.Statement.Parameters.Single().Value);
        Assert.False(none.ReadsAllOf("PayoutWithdrawals"), none.ToString());
    }

    [Fact]
    public async Task The_worker_finds_the_payouts_whose_state_in_BTCPay_Server_is_behind_among_those_alone()
    {
        var recorded = await RecordedAsync();
        const string behind = "(p.\"SyncedState\" IS NULL OR p.\"SyncedState\" = 'InProgress')";
        AnsweredBy(ExchangePayDbContext.UnsyncedPayoutIndex, Asked(recorded, Pass, behind), Asked(recorded, OthersAtWork, behind));
        // With accounts at work their rows are left out, and the question is still answered the same way.
        Assert.Contains(Asked(recorded, OthersAtWork, behind), plan => Flat(plan).Contains("p.\"HoldKey\" = ANY (", StringComparison.Ordinal));
        Assert.DoesNotContain(Asked(recorded, Pass, behind), plan => Flat(plan).Contains("p.\"HoldKey\" = ANY (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Whether_something_was_sent_from_an_account_since_its_balance_was_read_is_asked_by_the_time_of_the_request()
    {
        var recorded = await RecordedAsync();
        foreach (var part in new[] { Send, Pass, BalanceCheck })
        {
            AnsweredBy("IX_SettlementSteps_RequestedAt", Asked(recorded, part, "AS s WHERE s.\"RequestedAt\" >= @"));
            AnsweredBy("IX_PayoutWithdrawals_AccountKey_RequestedAt", Asked(recorded, part, "AND p.\"RequestedAt\" >= @"));
        }
    }

    [Fact]
    public async Task What_the_open_requests_of_an_account_hold_is_summed_over_the_open_ones_alone()
    {
        var recorded = await RecordedAsync();
        foreach (var part in new[] { Send, Pass, BalanceCheck })
        {
            AnsweredBy(ExchangePayDbContext.OpenRunsOfAccountIndex, Asked(recorded, part, "sum(s.\"ReservedAmount\")", "s.\"FinishedAt\" IS NULL"));
            // Open, and not sent yet: the account's rows without a time of sending are as few.
            AnsweredByOneOf([ExchangePayDbContext.OpenPayoutsOfAccountIndex, "IX_PayoutWithdrawals_AccountKey_RequestedAt"],
                Asked(recorded, part, "sum(p.\"PoolAmount\")", "p.\"FinishedAt\" IS NULL"));
        }
    }

    [Fact]
    public async Task The_worker_looks_for_pools_without_a_run_among_the_open_runs_or_the_runs_of_each_pool()
    {
        var recorded = await RecordedAsync();
        foreach (var part in new[] { Pass, OthersAtWork })
        {
            AnsweredByOneOf([ExchangePayDbContext.OpenRunsOfAccountIndex, "IX_SettlementRuns_PoolId_FinishedAt"],
                Asked(recorded, part, "\"SettlementPools\" AS s", "s0.\"PoolId\" = s.\"Id\" AND s0.\"FinishedAt\" IS NULL"));
        }
    }

    [Fact]
    public async Task A_request_that_ended_as_not_sent_is_looked_for_among_those_whose_time_has_not_run_out()
    {
        var recorded = await RecordedAsync();
        // Before anything is sent from the account, and for the other withdrawals of one payout: neither
        // names a time of the next lookup, so only the end of the looking narrows them down.
        AnsweredBy(ExchangePayDbContext.LookedForStepIndex,
            Asked(recorded, LateLookups, "s.\"State\" = 'NotSent'", "s.\"LookupUntil\" > @now", "s.\"LastLookupAt\" IS NULL OR"));
        AnsweredBy(ExchangePayDbContext.LookedForPayoutIndex,
            Asked(recorded, LateLookups, "p.\"HoldKey\" = @", "p.\"LookupUntil\" > @now", "p.\"LastLookupAt\" IS NULL OR"),
            Asked(recorded, LateLookups, "p.\"PayoutId\" = @", "p.\"LookupUntil\" > @now", "p.\"LastLookupAt\" IS NULL OR"));
        // The same looks are part of a pass before the worker sends a payout.
        AnsweredBy(ExchangePayDbContext.LookedForStepIndex,
            Asked(recorded, Pass, "s.\"State\" = 'NotSent'", "s.\"LookupUntil\" > @now", "s.\"LastLookupAt\" IS NULL OR"));
        AnsweredBy(ExchangePayDbContext.LookedForPayoutIndex,
            Asked(recorded, Pass, "p.\"PayoutId\" = @", "p.\"LookupUntil\" > @now", "p.\"LastLookupAt\" IS NULL OR"));
        // And an account is kept while one of its requests is still looked for.
        AnsweredBy(ExchangePayDbContext.LookedForStepIndex, Asked(recorded, AccountChecks, "s.\"State\" = 'NotSent' AND s.\"LookupUntil\" > @now"));
        AnsweredBy(ExchangePayDbContext.LookedForPayoutIndex, Asked(recorded, AccountChecks, "p.\"AccountId\" = @", "p.\"LookupUntil\" > @now"));
    }

    [Fact]
    public async Task Whether_an_id_a_person_gave_is_another_request_s_is_asked_by_the_id()
    {
        var recorded = await RecordedAsync();
        AnsweredBy("IX_SettlementSteps_ExternalId", Asked(recorded, IdTaken, "\"SettlementSteps\" AS s", "s.\"ExternalId\" = @"));
        AnsweredBy("IX_PayoutWithdrawals_HoldKey_ExternalId", Asked(recorded, IdTaken, "\"PayoutWithdrawals\" AS p", "p.\"ExternalId\" = @"));
        // Asked for a payout's withdrawal, for a transfer's and for a sale's; the id of a sale is not looked for among the payouts.
        Assert.Equal(5, Asked(recorded, IdTaken, "\"SettlementSteps\" AS s", "s.\"ExternalId\" = @").Length);
        Assert.Equal(4, Asked(recorded, IdTaken, "\"PayoutWithdrawals\" AS p", "p.\"ExternalId\" = @").Length);
    }

    [Fact]
    public async Task The_withdrawals_of_one_payout_are_found_by_the_payout_in_whatever_state_they_are()
    {
        var recorded = await RecordedAsync();
        AnsweredBy(ExchangePayDbContext.PayoutRowsIndex,
            Asked(recorded, Send, "p.\"PayoutId\" = @", "p.\"State\" = 'NotSent'"),
            Asked(recorded, PayoutPagesPart, "p.\"StoreId\" = @storeId AND p.\"PayoutId\" = @payoutId"),
            Asked(recorded, PayoutPagesPart, "p.\"PayoutId\" = @row_PayoutId"),
            Asked(recorded, PayoutPagesPart, "p.\"PayoutId\" = ANY (@ids)"));
    }

    [Fact]
    public async Task A_deposit_is_held_against_the_transaction_ids_of_the_plugin_s_own_withdrawals_by_the_id_in_small_letters()
    {
        var recorded = await RecordedAsync();
        AnsweredBy(ExchangePayDbContext.StepTxIdIndex, Asked(recorded, DepositRead, "\"SettlementSteps\" AS s", "lower(s.\"TxId\") = ANY (@txIds)"));
        AnsweredBy(ExchangePayDbContext.PayoutTxIdIndex, Asked(recorded, DepositRead, "\"PayoutWithdrawals\" AS p", "lower(p.\"TxId\") = ANY (@txIds)"));
    }

    [Fact]
    public async Task The_planner_reads_the_runs_of_its_pool_and_the_sales_of_the_day_and_no_other_run()
    {
        var recorded = await RecordedAsync();
        // When the pool's last run ended: the runs of one pool, of which there are more every day.
        AnsweredBy("IX_SettlementRuns_PoolId_FinishedAt", Asked(recorded, Plan, "max(s.\"FinishedAt\")", "s.\"PoolId\" = @"));
        // Whether one of them is open: the pool's runs, or the few runs that are open.
        AnsweredByOneOf(["IX_SettlementRuns_PoolId_FinishedAt", ExchangePayDbContext.OpenRunsOfAccountIndex],
            Asked(recorded, Plan, "s.\"PoolId\" = @", "s.\"FinishedAt\" IS NULL)"));
        AnsweredBy("IX_SettlementRuns_StoreId_Kind_CreatedAt", Asked(recorded, Plan, "SUM(r.\"PlannedValue\")"));
    }

    [Fact]
    public async Task A_transfer_that_was_sent_and_whose_arrival_nobody_awaits_yet_is_found_among_those_alone()
    {
        var recorded = await RecordedAsync();
        var asked = Asked(recorded, Pass, "UPDATE", "WHERE s.\"NotAwaited\" AND EXISTS");
        // Once in each of the two passes.
        Assert.Equal(2, asked.Length);
        AnsweredBy(ExchangePayDbContext.NotAwaitedRunIndex, asked);
    }

    [Fact]
    public async Task What_is_asked_before_an_account_is_removed_before_a_ledger_starts_anew_and_about_destinations_goes_through_the_open_runs()
    {
        var recorded = await RecordedAsync();
        AnsweredBy(ExchangePayDbContext.OpenRunsOfAccountIndex,
            // After a key changed, by the account's key; before it is removed, by its id.
            Asked(recorded, AccountChecks, "\"SettlementRuns\" AS s WHERE s.\"AccountKey\" = @", "s.\"FinishedAt\" IS NULL"),
            Asked(recorded, AccountChecks, "\"SettlementRuns\" AS s WHERE s.\"AccountId\" = @", "s.\"FinishedAt\" IS NULL"),
            Asked(recorded, Destinations, "s.\"DestinationId\" = ANY (@destinationIds)", "s.\"FinishedAt\" IS NULL OR"));
        // A store's open runs are also the first of its runs by the time of their end.
        AnsweredByOneOf([ExchangePayDbContext.OpenRunsOfAccountIndex, "IX_SettlementRuns_StoreId_FinishedAt_Id"],
            Asked(recorded, LedgerReset, "\"SettlementRuns\" AS s WHERE s.\"StoreId\" = @storeId AND s.\"FinishedAt\" IS NULL"));
        // The payout withdrawals on their way are those that are open or in one of a few states: the open
        // ones come from their own index, whatever else the question names.
        AnsweredBy(ExchangePayDbContext.OpenPayoutsOfAccountIndex,
            Asked(recorded, AccountChecks, "p.\"FinishedAt\" IS NULL OR p.\"State\" = 'Sending'", "p.\"AccountKey\" = @"),
            Asked(recorded, AccountChecks, "p.\"FinishedAt\" IS NULL OR p.\"State\" = 'Sending'", "p.\"AccountId\" = @"));
        Asked(recorded, LedgerReset, "p.\"FinishedAt\" IS NULL OR p.\"State\" = 'Sending'", "p.\"StoreId\" = @storeId");
    }

    [Fact]
    public async Task A_report_reads_what_ended_between_its_two_times_through_the_store_s_index_by_the_end()
    {
        var recorded = await RecordedAsync();
        const string ended = "\"FinishedAt\" >= @from";
        // The runs, and the sales of those runs: the runs of the week come from the index, their steps are looked up run by run.
        var runs = Asked(recorded, ReportsPart, "\"SettlementRuns\"", ended);
        Assert.Equal(2, runs.Length);
        AnsweredBy("IX_SettlementRuns_StoreId_FinishedAt_Id", runs);
        var sales = Assert.Single(runs, plan => plan.Touches("SettlementSteps"));
        Assert.True(sales.Uses(ExchangePayDbContext.StepSeqIndex), sales.ToString());
        AnsweredBy("IX_PayoutWithdrawals_StoreId_FinishedAt_Id", Asked(recorded, ReportsPart, "\"PayoutWithdrawals\"", ended));
    }

    [Fact]
    public async Task The_dashboard_counts_what_waits_for_a_person_among_the_few_rows_that_do()
    {
        var recorded = await RecordedAsync();
        // A store's dashboard is opened far more often than any page of the plugin, and the history only grows.
        // The runs that stopped for a person and the transfers to approve: two counts among the runs that have not ended.
        // A run stays in either state only until somebody decides, so both indexes over a run's state hold just the
        // few rows asked for, and so does the index of the runs that have not ended: which of the three the database
        // takes depends on what it knows of the table at that moment.
        var runs = Asked(recorded, DashboardPart, "count(*)", "\"SettlementRuns\"", "\"FinishedAt\" IS NULL");
        Assert.Equal(2, runs.Length);
        AnsweredByOneOf(
            ["IX_SettlementRuns_StoreId_State", "IX_SettlementRuns_State_LeaseUntil", ExchangePayDbContext.OpenRunsOfAccountIndex],
            runs);
        // The withdrawals that wait for a decision are looked for among the two states they can be in: either
        // index over a withdrawal's state holds just those. The ones with a difference nobody noted have an index of their own.
        var deciding = Asked(recorded, DashboardPart, "count(*)", "\"PayoutWithdrawals\"", "p.\"State\" IN ('Unknown', 'Accepted')");
        AnsweredByOneOf(["IX_PayoutWithdrawals_StoreId_State", "IX_PayoutWithdrawals_State_NextLookupAt"], deciding);
        var unnoted = Asked(recorded, DashboardPart, "count(*)", "\"PayoutWithdrawals\"", "p.\"Unnoted\"");
        AnsweredBy("IX_PayoutWithdrawals_Unnoted", unnoted);
        Assert.Equal((1, 1), (deciding.Length, unnoted.Length));
        Assert.Equal(2, Asked(recorded, DashboardPart, "count(*)", "\"PayoutWithdrawals\"").Length);
    }

    [Fact]
    public async Task The_page_of_the_runs_reads_the_addresses_the_decisions_and_the_pauses_it_shows_however_many_were_kept()
    {
        var recorded = await RecordedAsync();
        var asked = recorded[SettlementPagesPart];
        Assert.All(KeptBesideRuns, table => Assert.Contains(asked, plan => plan.Touches(table)));
        Assert.All(asked, plan => Assert.All(KeptBesideRuns, table => Assert.False(plan.ReadsAllOf(table), plan.ToString())));

        // The addresses in use are the rows of an index of their own: a replaced address is not looked at.
        var inUse = Asked(recorded, SettlementPagesPart, "\"SettlementDestinations\" AS s WHERE s.\"StoreId\" = @", "AND s.\"ReplacedAt\" IS NULL");
        Assert.All(inUse, plan => Assert.DoesNotContain("ANY (", Flat(plan), StringComparison.Ordinal));
        AnsweredBy(ExchangePayDbContext.CurrentDestinationIndex, inUse);
        // The replaced addresses the listed transfers went to are found by their ids, and so are the
        // addresses whose last arrival is asked.
        AnsweredBy("PK_SettlementDestinations",
            Asked(recorded, SettlementPagesPart, "\"SettlementDestinations\" AS s WHERE s.\"Id\" = ANY (@replacedIds) AND s.\"StoreId\" = @"),
            Asked(recorded, SettlementPagesPart, "SELECT max(", "\"SettlementDestinations\" AS s WHERE s.\"Id\" = ANY (@shownDestinationIds)"));
        // Who decided about a run is looked up by the run, for the runs that are listed.
        AnsweredBy("IX_ExchangePayDecisions_RunId", Asked(recorded, SettlementPagesPart, "\"ExchangePayDecisions\"", "\"RunId\" = ANY ("));
        // The pauses in force are the rows of an index of their own: a lifted pause is not looked at.
        AnsweredBy("IX_SettlementPauses_Scope_Reason", Asked(recorded, SettlementPagesPart, "\"SettlementPauses\"", "\"LiftedAt\" IS NULL"));
    }

    private Task<Recorded> RecordedAsync() => database.Recorded ??= RecordAsync();

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    /// <summary>
    /// A store in the middle of its work on top of a long history, and one turn of every part of the
    /// plugin that asks about runs, steps or payout withdrawals. Returns how PostgreSQL runs each
    /// statement they sent.
    /// </summary>
    private async Task<Recorded> RecordAsync()
    {
        var recording = new RecordingDatabase(database);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<ISettlementPrices>(new Prices());
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording);
        });
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = QuietStore });
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = NewStore });
        var account = await host.AddAccountAsync(Store, "okx", configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
            fake.SupportsTrading = true;
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = true, IpRestricted = true };
        });
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true, \"PayPayouts\" = true, \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.Price = 1m;
        account.Exchange.Money.SetBalance("USDT", 1000m);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC" }, User));
        host.Advance(TimeSpan.FromSeconds(1));

        // A deposit that was paid to an invoice: the store's pool has something to sell.
        host.OpenInvoice(Store, "inv-plans");
        account.Exchange.Put(host.Deposit("d-paid", 25m));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var paid = await host.DepositDecisions.AssignDepositAsync(Store, (await host.DepositAsync("d-paid")).Id, "inv-plans");
        Assert.True(paid.Ok, paid.Error);
        // An exchange account of another store whose work all ended long ago.
        var quiet = await host.AddAccountAsync(QuietStore, "okx", uid: "quiet");
        await FillWithHistoryAsync(account, quiet);

        var parts = new Dictionary<string, IReadOnlyList<QueryPlan>>(StringComparer.Ordinal);
        async Task RecordPartAsync(string part, Func<Task> work)
        {
            recording.Clear();
            await work();
            parts[part] = await recording.PlansAsync();
        }
        var holdKey = account.AccountKey;
        var payouts = host.Get<PayoutWithdrawals>();
        var worker = host.Get<SettlementWorker>();

        await RecordPartAsync(Send, async () =>
        {
            host.Payouts.Put(Store, "payout-plans", "USDT", 25m, Destination);
            var started = await payouts.StartAsync(new PayoutSendRequest
            {
                StoreId = Store, PayoutId = "payout-plans", UserId = User, AccountId = account.Id,
                Amount = 25m, Destination = Destination, Fee = 1m, Total = 26m, LookedAtHistory = false
            });
            Assert.True(started.Outcome == PayoutStartOutcome.Started, started.Refusal);
        });
        await RecordPartAsync(Pass, async () =>
        {
            await SyncAsync(host);
            await worker.PassAsync();
            await SyncAsync(host);
            await worker.PassAsync();
        });
        await RecordPartAsync(OthersAtWork, async () =>
        {
            await worker.FindAsync(["okx:at-work", "okx:history5"], CancellationToken.None);
            await payouts.FindWorkAsync(["okx:at-work", "okx:history5"], CancellationToken.None);
        });
        await RecordPartAsync(BalanceCheck, async () =>
            Assert.NotNull(await host.Get<SettlementChecks>().CheckAccountAsync(account.AccountKey, hourly: false)));
        await RecordPartAsync(LateLookups, async () =>
        {
            var requests = host.Get<MoneyRequests>();
            await requests.LookUpLateAsync(holdKey, host.Get<SettlementBooking>(), beforeSend: false);
            await requests.LookUpLateAsync(holdKey, host.Get<SettlementBooking>(), beforeSend: true);
            await host.Get<PayoutLateResults>().LookUpForPayoutAsync("history-payout500", "history-w500");
        });
        await RecordPartAsync(IdTaken, async () =>
        {
            await using var db = recording.CreateDbContext();
            // A payout's withdrawal, a transfer and a sale of the history, each asked about an id that is
            // another request's of the same exchange account and about one that is nobody's.
            var payout = await db.PayoutWithdrawals.AsNoTracking().SingleAsync(w => w.Id == "history-w500");
            Assert.NotNull(await PayoutWithdrawals.IdTakenAsync(db, payout, "history-ext-w502", CancellationToken.None));
            Assert.Null(await PayoutWithdrawals.IdTakenAsync(db, payout, "the-id-of-nobody", CancellationToken.None));
            var transfer = await db.SettlementSteps.AsNoTracking().SingleAsync(step => step.Id == "history-step498-1");
            var transferRun = await db.SettlementRuns.AsNoTracking().SingleAsync(run => run.Id == transfer.RunId);
            Assert.Equal(SettlementStepKind.Withdraw, transfer.Kind);
            Assert.NotNull(await SettlementDecisions.IdTakenAsync(db, transfer, transferRun, "history-ext-w500", CancellationToken.None));
            Assert.Null(await SettlementDecisions.IdTakenAsync(db, transfer, transferRun, "the-id-of-nobody", CancellationToken.None));
            var sale = await db.SettlementSteps.AsNoTracking().SingleAsync(step => step.Id == "history-step500-2");
            var saleRun = await db.SettlementRuns.AsNoTracking().SingleAsync(run => run.Id == sale.RunId);
            Assert.Equal(SettlementStepKind.Sell, sale.Kind);
            Assert.NotNull(await SettlementDecisions.IdTakenAsync(db, sale, saleRun, "history-ext-s502-2", CancellationToken.None));
        });
        await RecordPartAsync(DepositRead, async () =>
        {
            // Nobody asked for these, and each names a transaction: the plugin asks whether it sent that
            // one itself. Two are withdrawals of the history, written by this exchange in other letters.
            var paidOut = await database.ScalarAsync<string>($"SELECT \"TxId\" FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" = 'history-w500'");
            var transferred = await database.ScalarAsync<string>($"SELECT \"TxId\" FROM \"{S}\".\"SettlementSteps\" WHERE \"Id\" = 'history-step498-1'");
            account.Exchange.Put(host.Deposit("d-stray", 7m, txId: "0xNobodyKnowsThisOne"));
            account.Exchange.Put(host.Deposit("d-paid-out", 25m, txId: paidOut.ToUpperInvariant()));
            account.Exchange.Put(host.Deposit("d-transferred", 24m, txId: transferred.ToLowerInvariant()));
            await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
            Assert.NotEqual(DepositService.OwnWithdrawalReason, (await host.DepositAsync("d-stray")).Reason);
            Assert.Equal(DepositService.OwnWithdrawalReason, (await host.DepositAsync("d-paid-out")).Reason);
            Assert.Equal(DepositService.OwnWithdrawalReason, (await host.DepositAsync("d-transferred")).Reason);
        });
        await RecordPartAsync(AccountChecks, async () =>
        {
            // The exchange names no account for the new key, so nothing shows that it reads the same
            // account: the plugin asks whether money is at stake there. Then the account is removed.
            host.Exchanges.Register("rotated-key-plans", new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));
            var changed = await host.Accounts.UpdateAsync(QuietStore, quiet.Id, new AccountUpdate
            {
                ApiKey = "rotated-key-plans", ApiSecret = "new-secret", Passphrase = "new-passphrase"
            });
            Assert.True(changed.Ok, string.Join(" ", changed.Errors));
            Assert.NotNull((await host.AccountRowAsync(quiet.Id)).KeyChangedAt);
            var removed = await host.Accounts.DeleteAsync(QuietStore, quiet.Id);
            Assert.True(removed.Ok, string.Join(" ", removed.Errors));
        });
        // A new ledger is started for the pause that says the books do not add up.
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") " +
            $"VALUES ('pause-plans', 'store:{QuietStore}', 'LedgerMismatch', '', now())");
        await RecordPartAsync(LedgerReset, async () =>
            Assert.Null(await host.Get<SettlementLedger>().ResetLedgerAsync(QuietStore, User, "pause-plans", "plans")));
        await RecordPartAsync(Destinations, async () =>
        {
            await using var db = recording.CreateDbContext();
            Assert.Empty(await SettlementForwarding.BusyAsync(db, ["history-dest1", "history-dest2"], CancellationToken.None));
        });
        await RecordPartAsync(Plan, async () =>
        {
            // A pool whose runs fill a part of the history, with something to sell again.
            await database.ExecuteAsync(
                $"INSERT INTO \"{S}\".\"SettlementPools\" (\"Id\", \"StoreId\", \"AccountKey\", \"Asset\", \"Available\", \"Reserved\", \"Shortfall\", \"FailedRuns\", \"UpdatedAt\") " +
                $"VALUES ('history-pool0', '{Store}', '{account.AccountKey}', 'BTC', 5, 0, 0, 0, now())");
            await host.Get<SettlementPlanner>().PlanAsync("history-pool0");
        });
        await RecordPartAsync(PayoutPagesPart, async () =>
        {
            var pages = host.Get<PayoutPages>();
            await pages.ReadListAsync(Store);
            await pages.ReadListAsync(Store, new PayoutListQuery(Asset: "USDT"));
            await pages.ReadListAsync(Store, new PayoutListQuery(Payout: "history-payout500"));
            await pages.ReadListAsync(Store, new PayoutListQuery(State: "failed"));
            // The lists that are paged through on request: what needs a person, and what has not ended, narrowed.
            Assert.True((await pages.ReadListAsync(Store, new PayoutListQuery(Show: PayoutPages.NeedsList, Skip: 50))).ShowsNeeds);
            Assert.True((await pages.ReadListAsync(Store, new PayoutListQuery(Show: PayoutPages.OpenList))).ShowsOpen);
            Assert.NotNull((await pages.ReadListAsync(Store, new PayoutListQuery(Show: PayoutPages.OpenList, State: "Queued", Asset: "USDT", Skip: 50))).OpenFilter.State);
            Assert.NotNull((await pages.ReadListAsync(Store, new PayoutListQuery(Show: PayoutPages.OpenList, State: "Unknown"))).OpenFilter.State);
            Assert.NotNull(await pages.ReadWithdrawalAsync(Store, "history-w500"));
            await pages.ReadSendAsync(Store, ["payout-plans", "history-payout500"]);
        });
        await RecordPartAsync(NewStorePages, async () => await host.Get<PayoutPages>().ReadListAsync(NewStore));
        await FillWithWhatIsKeptBesideRunsAsync(account);
        await RecordPartAsync(SettlementPagesPart, async () =>
        {
            var pages = host.Get<SettlementOverview>();
            var page = await pages.ReadPageAsync(Store);
            // The page shows the addresses in use, when a transfer last arrived at each, and the pause in force.
            Assert.Equal(["history-dest0", "history-dest1", "history-dest2"], page.Destinations.Select(d => d.Id));
            Assert.All(page.Destinations, d => Assert.NotNull(d.LastArrivalAt));
            Assert.Single(page.Pauses);
            Assert.Contains(page.History, run => run.Kind == SettlementRunKind.Forward);
            await pages.ReadPageAsync(Store, new RunListQuery(Account: account.Id));
            await pages.ReadPageAsync(Store, new RunListQuery(Kind: "forward"));
            await pages.ReadPageAsync(Store, new RunListQuery(State: "failed"));
            Assert.NotNull(await pages.ReadRunAsync(Store, "history-run20"));
        });
        await RecordPartAsync(ReportsPart, async () =>
        {
            // A week of the history, a hundred days back: the store's runs and payout withdrawals that ended in it.
            var granted = new GrantedPermissions((Store, Policies.CanModifyStoreSettings), (Store, Policies.CanManagePayouts));
            var to = host.Now.AddDays(-100);
            var runs = new QueryContext(Store, to.AddDays(-7), to);
            await new SettlementRunsReport(recording, host.Get<RemovalState>(), granted.Request(), host.Logs.For<StoreReport>()).Query(runs, CancellationToken.None);
            var withdrawals = new QueryContext(Store, to.AddDays(-7), to);
            await new PayoutWithdrawalsReport(recording, host.Get<RemovalState>(), granted.Request(), host.Logs.For<StoreReport>()).Query(withdrawals, CancellationToken.None);
            // One of each ended every 864 seconds, a fifth of them in the store: 140 in a week, give or take the one at its edge.
            Assert.InRange(runs.Data.Count, 139, 141);
            Assert.InRange(withdrawals.Data.Count, 139, 141);
            // Two of three runs sold, and their sales are added up; the third was sent to a main account, and what arrived is there.
            Assert.Contains(runs.Data, row => Equals(row[2], SettlementRunsReport.SaleWord) && row[9] is not null);
            Assert.Contains(runs.Data, row => Equals(row[2], SettlementRunsReport.TransferWord) && row[9] is not null);
        });
        await RecordPartAsync(DashboardPart, async () =>
        {
            var box = await host.Get<StoreDashboard>().ReadAsync(Store);
            // The store has its one account; what waits among the history is whatever the parts before left.
            Assert.Equal(1, box?.Accounts);
        });
        return new Recorded(parts);
    }

    /// <summary>
    /// What a long history leaves beside the runs, written once every other part has done its work, so
    /// that none of them finds an address to send to: the seven addresses the transfers of the history
    /// went to, three of them still in use by the store under test and four replaced; twenty thousand
    /// addresses that were replaced, twenty thousand decisions about ended runs and twenty thousand
    /// pauses that were lifted, a fifth of each in the store under test; and one pause in force.
    /// </summary>
    private async Task FillWithWhatIsKeptBesideRunsAsync(TestAccount account)
    {
        var store = $"CASE WHEN i % 5 = 0 THEN '{Store}' ELSE 'history-store' || (i % 5) END";
        const string kept = "generate_series(1, 20000) i";
        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."SettlementDestinations" ("Id","StoreId","MainAccountId","MainAccountKey","Asset","NetworkId","Chain","Address","ReadAt",
                 "ConfirmedAt","ConfirmedBy","ProvenAt","ReplacedAt")
             SELECT 'history-dest' || n, '{Store}', 'history-main', 'okx:history-main', 'A' || n, 'tron', 'TRX', 'T' || md5('dest' || n),
                 now() - interval '500 days', now() - interval '500 days', '{User}', now() - interval '499 days',
                 CASE WHEN n > 2 THEN now() - interval '100 days' END
             FROM generate_series(0, 6) n;

             INSERT INTO "{S}"."SettlementDestinations" ("Id","StoreId","MainAccountId","MainAccountKey","Asset","NetworkId","Chain","Address","ReadAt",
                 "ConfirmedAt","ConfirmedBy","ProvenAt","ReplacedAt")
             SELECT 'old-dest' || i, {store}, 'history-main' || (i % 3), 'okx:history-main' || (i % 3), (ARRAY['USDT','USDC','BTC','ETH'])[i % 4 + 1],
                 'tron', 'TRX', 'T' || md5('old' || i), now() - (i + 200) * interval '1 hour', now() - (i + 199) * interval '1 hour', 'user-history',
                 now() - (i + 198) * interval '1 hour', now() - (i + 100) * interval '1 hour'
             FROM {kept};

             INSERT INTO "{S}"."ExchangePayDecisions" ("Id","StoreId","UserId","At","Action","RunId","Details","Note")
             SELECT 'history-decision' || i, {store}, 'user-history', now() - (i + 100) * interval '1 hour', 'ConfirmArrival', 'history-run' || (i * 2),
                 '{"{}"}', ''
             FROM {kept};

             INSERT INTO "{S}"."SettlementPauses" ("Id","Scope","Reason","Detail","CreatedAt","CreatedBy","LiftedAt","LiftedBy")
             SELECT 'history-pause' || i,
                 CASE WHEN i % 5 = 0 THEN 'store:{Store}' WHEN i % 5 = 1 THEN '{SettlementPauseData.AccountScope(account.AccountKey)}'
                      ELSE 'store:history-store' || (i % 5) END,
                 (ARRAY['ByPerson','PriceFarOff','LateResult'])[i % 3 + 1], '', now() - (i + 100) * interval '1 hour', 'user-history',
                 now() - (i + 99) * interval '1 hour', 'user-history'
             FROM {kept};

             INSERT INTO "{S}"."SettlementPauses" ("Id","Scope","Reason","Detail","CreatedAt","CreatedBy")
             VALUES ('pause-in-force', 'store:{Store}', 'ByPerson', '', now(), '{User}');

             ANALYZE "{S}"."SettlementDestinations";
             ANALYZE "{S}"."ExchangePayDecisions";
             ANALYZE "{S}"."SettlementPauses";
             """);
    }

    /// <summary>
    /// Four hundred days of ended work, half of it on the account under test, a fortieth on the account
    /// at rest and a fifth of it in the store under test: withdrawals that paid payouts, runs that sold
    /// and runs that sent to a main account, with their steps. A few of each ended without sending, as they do; all of it ended
    /// days ago, so nothing of it is looked for any more.
    /// </summary>
    private async Task FillWithHistoryAsync(TestAccount account, TestAccount quiet)
    {
        var store = $"CASE WHEN i % 5 = 0 THEN '{Store}' ELSE 'history-store' || (i % 5) END";
        var accountId = $"CASE WHEN i % 2 = 0 THEN '{account.Id}' WHEN i % 19 = 3 THEN '{quiet.Id}' ELSE 'history' || (i % 19) END";
        var accountKey = $"CASE WHEN i % 2 = 0 THEN '{account.AccountKey}' WHEN i % 19 = 3 THEN '{quiet.AccountKey}' ELSE 'okx:history' || (i % 19) END";
        const string asset = "(ARRAY['USDT','USDC','BTC','ETH'])[i % 4 + 1]";
        var moments = string.Format(CultureInfo.InvariantCulture,
            "(SELECT i, now() - (({0} - i) * 864 + 3 * 86400) * interval '1 second' AS t FROM generate_series(1, {0}) i) history", History);

        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."PayoutWithdrawals" ("Id","PayoutId","StoreId","AccountId","AccountKey","HoldKey","Asset","NetworkId","Chain","Address",
                 "PayoutAmount","RequestAmount","ConfirmedFee","FeeMode","ClientId","PoolAmount","State","SyncedState","ExternalId","RawStatus","TxId","Fee",
                 "ReportedAmount","RequestedAt","AnsweredAt","LookupUntil","LookupCount","StartedBy","CreatedAt","UpdatedAt","FinishedAt")
             SELECT 'history-w' || i, 'history-payout' || i, {store}, {accountId}, {accountKey}, {accountKey}, {asset}, 'tron', 'TRX', 'T' || md5(i::text),
                 25, 25, 1, 'OnTop', 'history-client-w' || i, 0,
                 CASE WHEN i % 50 = 0 THEN 'NotSent' WHEN i % 50 = 1 THEN 'Failed' ELSE 'Completed' END,
                 CASE WHEN i % 50 IN (0, 1) THEN 'AwaitingPayment' ELSE 'Completed' END,
                 'history-ext-w' || i, 'ok', 'HistoryTxW' || md5(i::text), 1, 25,
                 t, t + interval '2 seconds', t + interval '1 day', 1, 'user-history', t - interval '1 minute', t + interval '5 minutes', t + interval '5 minutes'
             FROM {moments};

             INSERT INTO "{S}"."SettlementRuns" ("Id","StoreId","AccountId","AccountKey","HoldKey","Kind","Asset","TargetAsset","PoolId","Amount",
                 "ReservedAmount","State","Reason","IsProof","DestinationId","ExpectedArrival","ArrivalState","ArrivalDepositId","ArrivedAmount","ArrivedAt",
                 "CreatedAt","UpdatedAt","FinishedAt")
             SELECT 'history-run' || i, {store}, {accountId}, {accountKey}, {accountKey},
                 CASE WHEN i % 3 = 0 THEN 'Forward' ELSE 'Convert' END, {asset}, CASE WHEN i % 3 = 0 THEN NULL ELSE 'EUR' END,
                 'history-pool' || (i % 40), 25, 0,
                 CASE WHEN i % 40 = 7 THEN 'Failed' WHEN i % 40 = 8 THEN 'Cancelled' ELSE 'Done' END, '', false,
                 CASE WHEN i % 3 = 0 THEN 'history-dest' || (i % 7) END, CASE WHEN i % 3 = 0 THEN 24 END,
                 CASE WHEN i % 3 = 0 THEN 'Arrived' ELSE 'None' END, CASE WHEN i % 3 = 0 THEN 'history-arrival' || i END,
                 CASE WHEN i % 3 = 0 THEN 24 END, CASE WHEN i % 3 = 0 THEN t + interval '20 minutes' END,
                 t - interval '1 minute', t + interval '10 minutes', t + interval '10 minutes'
             FROM {moments};

             INSERT INTO "{S}"."SettlementSteps" ("Id","RunId","Seq","Kind","ClientId","Asset","Amount","Market","Chain","NetworkId","Address","State",
                 "ExternalId","RawStatus","Sold","Received","Fee","FeeAsset","TxId","RequestedAt","AnsweredAt","LookupUntil","LookupCount","CreatedAt","UpdatedAt")
             SELECT 'history-step' || i || '-' || n, 'history-run' || i, n,
                 CASE WHEN i % 3 = 0 THEN 'Withdraw' WHEN n = 1 THEN 'TransferToTrading' ELSE 'Sell' END,
                 'history-client-s' || i || '-' || n, {asset}, 25,
                 CASE WHEN i % 3 <> 0 AND n = 2 THEN 'BTC-EUR' END,
                 CASE WHEN i % 3 = 0 THEN 'TRX' END, CASE WHEN i % 3 = 0 THEN 'tron' END, CASE WHEN i % 3 = 0 THEN 'T' || md5(i::text) END,
                 CASE WHEN i % 40 = 7 AND n = 2 THEN 'NotSent' WHEN i % 40 = 8 AND n = 2 THEN 'Cancelled' ELSE 'Done' END,
                 'history-ext-s' || i || '-' || n, 'ok', 25, 24, 1, 'USDT',
                 CASE WHEN i % 3 = 0 THEN 'HistoryTxS' || md5(i::text || n::text) END,
                 CASE WHEN i % 40 = 8 AND n = 2 THEN NULL ELSE t + n * interval '1 minute' END,
                 CASE WHEN i % 40 = 8 AND n = 2 THEN NULL ELSE t + n * interval '1 minute' + interval '2 seconds' END,
                 CASE WHEN i % 40 = 8 AND n = 2 THEN NULL ELSE t + n * interval '1 minute' + interval '1 day' END,
                 1, t, t + interval '10 minutes'
             FROM {moments} CROSS JOIN generate_series(1, 2) n
             WHERE i % 3 <> 0 OR n = 1;

             ANALYZE "{S}"."PayoutWithdrawals";
             ANALYZE "{S}"."SettlementRuns";
             ANALYZE "{S}"."SettlementSteps";
             """);
    }
}
