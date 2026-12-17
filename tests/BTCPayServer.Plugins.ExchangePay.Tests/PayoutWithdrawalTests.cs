using System.Net;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The withdrawal that pays a payout, from the Send page's request
/// to its end, against a pretend exchange and a pretend BTCPay.
/// </summary>
public sealed partial class PayoutWithdrawalTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-payout-withdrawals";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string TronAddress = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string Destination = "tron:" + TronAddress;

    private sealed record Setup(TestHost Host, TestAccount Account)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public PayoutWithdrawals Payouts => Host.Get<PayoutWithdrawals>();
        public FakePayoutGateway Gateway => Host.Payouts;
    }

    private static void Pays(FakeExchange fake)
    {
        fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
        fake.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m, withdrawPrecision: 2);
        fake.SupportsWithdrawal = true;
        fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
    }

    /// <summary>A store with one account that may pay payouts, and a balance nothing of the ledger claims.</summary>
    private async Task<Setup> SetupAsync(string exchange = "okx", decimal balance = 1000m, Action<FakeExchange>? configure = null)
    {
        var host = await TestHost.CreateAsync(database);
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await AddPayingAsync(host, Store, exchange, balance, configure);
        return new Setup(host, account);
    }

    private async Task<TestAccount> AddPayingAsync(TestHost host, string storeId, string exchange, decimal balance, Action<FakeExchange>? configure = null,
        string? uid = null)
    {
        var account = await host.AddAccountAsync(storeId, exchange, uid: uid, configure: fake =>
        {
            Pays(fake);
            configure?.Invoke(fake);
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = true, \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.SetBalance("USDT", balance);
        return account;
    }

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private async Task PassAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        await setup.Worker.PassAsync();
    }

    /// <summary>Makes everything about the payout withdrawals older, so that what is due later is due now.</summary>
    private async Task AgeAsync(TimeSpan by)
    {
        var seconds = (int)by.TotalSeconds;
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"CreatedAt\" = \"CreatedAt\" - interval '{seconds} seconds', " +
            $"\"RequestedAt\" = \"RequestedAt\" - interval '{seconds} seconds', \"LookupUntil\" = \"LookupUntil\" - interval '{seconds} seconds', " +
            $"\"BalanceBeforeAt\" = \"BalanceBeforeAt\" - interval '{seconds} seconds', " +
            $"\"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{seconds} seconds', \"LastLookupAt\" = \"LastLookupAt\" - interval '{seconds} seconds', " +
            $"\"NextLookupAt\" = \"NextLookupAt\" - interval '{seconds} seconds', \"AnsweredAt\" = \"AnsweredAt\" - interval '{seconds} seconds'; " +
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"WithdrawalLookupNotBefore\" = \"WithdrawalLookupNotBefore\" - interval '{seconds} seconds'; " +
            $"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = \"CreditedSeenAt\" - interval '{seconds} seconds'");
    }

    private static PayoutSendRequest Seen(Setup setup, string payoutId, decimal amount, decimal fee = 1m, bool looked = false, string? accountId = null) => new()
    {
        StoreId = Store, PayoutId = payoutId, UserId = User, AccountId = accountId ?? setup.Account.Id,
        Amount = amount, Destination = Destination, Fee = fee, Total = amount + fee, LookedAtHistory = looked
    };

    /// <summary>A payout that awaits payment, and a press on Send for it with the figures the page showed.</summary>
    private static async Task<PayoutStartResult> StartAsync(Setup setup, string payoutId, decimal amount, decimal fee = 1m, bool looked = false)
    {
        setup.Gateway.Put(Store, payoutId, "USDT", amount, Destination);
        return await setup.Payouts.StartAsync(Seen(setup, payoutId, amount, fee, looked));
    }

    private async Task<PayoutWithdrawalData> RowAsync(string rowId)
    {
        await using var db = database.CreateContext();
        return await db.PayoutWithdrawals.AsNoTracking().SingleAsync(w => w.Id == rowId);
    }

    private async Task<List<PayoutWithdrawalData>> RowsAsync()
    {
        await using var db = database.CreateContext();
        return await db.PayoutWithdrawals.AsNoTracking().OrderBy(w => w.CreatedAt).ToListAsync();
    }

    private async Task<string> AddPoolAsync(Setup setup, decimal available, string storeId = Store, string? accountKey = null)
    {
        var id = "pool-" + Guid.NewGuid().ToString("N")[..8];
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"SettlementPools\" (\"Id\", \"StoreId\", \"AccountKey\", \"Asset\", \"Available\", \"Reserved\", \"Shortfall\", \"FailedRuns\", \"UpdatedAt\") " +
            $"VALUES ('{id}', '{storeId}', '{accountKey ?? setup.Account.AccountKey}', 'USDT', {available.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 0, 0, 0, now()); " +
            $"INSERT INTO \"{S}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"CreatedAt\", \"Note\") " +
            $"VALUES ('{id}', 'DepositCredit', {available.ToString(System.Globalization.CultureInfo.InvariantCulture)}, now(), 'test')");
        return id;
    }

    /// <summary>The hourly check finds the pools equal to their entries and to what open rows hold, and no hold without a holder.</summary>
    private static async Task BooksAreRightAsync(Setup setup)
    {
        var checks = setup.Host.Get<SettlementChecks>();
        Assert.Empty(await checks.CheckBooksAsync());
        Assert.Equal(0, await checks.FreeStaleHoldsAsync());
    }

    private async Task<SettlementPoolData> PoolAsync(string poolId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.Id == poolId);
    }

    private async Task<string?> HolderAsync(Setup setup)
    {
        await using var db = database.CreateContext();
        var holdKey = (await db.PayoutWithdrawals.AsNoTracking().Select(w => w.HoldKey).FirstAsync());
        return await db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == holdKey).Select(l => l.HeldBy).FirstOrDefaultAsync();
    }

    private static List<FakeMoneyRequest> Withdrawals(Setup setup) => setup.Money.Requests.Where(r => r.Kind == "withdraw").ToList();

    // ---- A payout has one withdrawal -----------------------------------------------------------

    [Fact]
    public async Task Send_writes_the_withdrawal_first_and_then_marks_the_payout()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 4m);

        var result = await StartAsync(setup, "p1", 25m);

        Assert.Equal(PayoutStartOutcome.Started, result.Outcome);
        var row = await RowAsync(result.RowId!);
        Assert.Equal(PayoutWithdrawalState.Queued, row.State);
        Assert.Equal(PayoutWithdrawals.InProgressMark, row.SyncedState);
        Assert.Equal(("p1", Store, setup.Account.Id, User), (row.PayoutId, row.StoreId, row.AccountId, row.StartedBy));
        Assert.Equal(("USDT", "tron", "TRX", TronAddress, (string?)null), (row.Asset, row.NetworkId, row.Chain, row.Address, row.Memo));
        Assert.Equal((25m, 25m, 1m, PayoutFeeMode.OnTop), (row.PayoutAmount, row.RequestAmount, row.ConfirmedFee, row.FeeMode));
        // What the store's own pool has goes first; the rest comes from funds nothing claims.
        Assert.Equal((poolId, 4m), (row.PoolId, row.PoolAmount));
        Assert.Equal((0m, 4m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Null(row.RequestedAt);
        Assert.Null(row.FinishedAt);

        var payout = setup.Gateway["p1"];
        Assert.Equal(PayoutState.InProgress, payout.State);
        Assert.Equal(row.Id, PayoutProof.RowIdOf(payout.Proof));

        await using (var db = database.CreateContext())
        {
            var decision = await db.Decisions.AsNoTracking().SingleAsync(d => d.Id == row.DecisionId);
            Assert.Equal((PayoutWithdrawals.SendAction, User, row.Id, setup.Account.Id), (decision.Action, decision.UserId, decision.PayoutWithdrawalId, decision.AccountId));
        }
        // Nothing was sent by the page.
        Assert.Empty(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
    }

    [Fact]
    public async Task A_payout_has_one_withdrawal_whatever_BTCPay_says()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, first.Outcome);

        // In progress: refused by the payout's state.
        var again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal((PayoutStartOutcome.Refused, PayoutWithdrawals.NotAwaitingPaymentText), (again.Outcome, again.Refusal));

        // Somebody set the payout back behind the plugin's back: the row refuses the second withdrawal.
        setup.Gateway.Change("p1", p => p with { State = PayoutState.AwaitingPayment, Proof = null });
        again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal((PayoutStartOutcome.Refused, PayoutWithdrawals.AlreadyStartedText), (again.Outcome, again.Refusal));
        Assert.Single(await RowsAsync());

        // And the database refuses it when two requests race past that check.
        await using var db = database.CreateContext();
        var row = await db.PayoutWithdrawals.AsNoTracking().SingleAsync();
        row.Id = "second";
        row.ClientId = "another-client-id";
        row.DecisionId = null;
        db.PayoutWithdrawals.Add(row);
        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(ExchangePayDbContext.OpenPayoutIndex, refused.InnerException!.Message);
    }

    [Fact]
    public async Task Send_refuses_what_is_not_what_the_person_saw()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        // Another fee than the page showed: nothing is written, and the new figures come back.
        var changed = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, fee: 0.5m));
        Assert.Equal(PayoutStartOutcome.Changed, changed.Outcome);
        Assert.Equal((1m, 26m), (changed.Plan!.Fee, changed.Plan.Total));

        // Another amount.
        changed = await setup.Payouts.StartAsync(Seen(setup, "p1", 24m));
        Assert.Equal(PayoutStartOutcome.Changed, changed.Outcome);

        // Another destination.
        changed = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m) with { Destination = "ethereum:0x52908400098527886E0F7030069857D2E4169EE7" });
        Assert.Equal(PayoutStartOutcome.Changed, changed.Outcome);

        Assert.Empty(await RowsAsync());
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Empty(setup.Gateway.Marks);
    }

    [Fact]
    public async Task Send_refuses_a_payout_that_cannot_be_paid()
    {
        var setup = await SetupAsync();

        var missing = await setup.Payouts.StartAsync(Seen(setup, "nope", 25m));
        Assert.Equal((PayoutStartOutcome.Refused, PayoutWithdrawals.PayoutGoneText), (missing.Outcome, missing.Refusal));

        setup.Gateway.Put(Store, "done", "USDT", 25m, Destination, PayoutState.Completed);
        Assert.Equal(PayoutWithdrawals.NotAwaitingPaymentText, (await setup.Payouts.StartAsync(Seen(setup, "done", 25m))).Refusal);

        setup.Gateway.Put(Store, "unpriced", "USDT", null, Destination);
        Assert.Equal(PayoutWithdrawals.NoAmountText, (await setup.Payouts.StartAsync(Seen(setup, "unpriced", 25m))).Refusal);

        setup.Gateway.Put(Store, "bad", "USDT", 25m, "nowhere");
        Assert.StartsWith("The payout's destination cannot be read", (await setup.Payouts.StartAsync(Seen(setup, "bad", 25m))).Refusal);

        // Another store's payout is not this store's.
        setup.Gateway.Put("another-store", "theirs", "USDT", 25m, Destination);
        Assert.Equal(PayoutWithdrawals.PayoutGoneText, (await setup.Payouts.StartAsync(Seen(setup, "theirs", 25m))).Refusal);

        Assert.Empty(await RowsAsync());
        Assert.Empty(setup.Gateway.Marks);
    }

    // ---- Amounts and fees ----------------------------------------------------------------------

    [Fact]
    public async Task With_the_fee_on_top_the_amount_is_requested_and_amount_and_fee_leave_the_pool()
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal((26m, 74m), (started.Plan!.PoolAmount, (await PoolAsync(poolId)).Available));

        await PassAsync(setup);

        var request = Assert.Single(Withdrawals(setup));
        Assert.Equal(25m, request.Amount);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(request.Id, row.ExternalId);
        Assert.Equal(1000m, row.BalanceBefore);

        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "0xabc"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "0xabc", (decimal?)1m), (row.State, row.TxId, row.Fee));
        Assert.NotNull(row.FinishedAt);
        var pool = await PoolAsync(poolId);
        Assert.Equal((74m, 0m), (pool.Available, pool.Reserved));
        await using var db = database.CreateContext();
        var entry = await db.SettlementEntries.AsNoTracking().SingleAsync(e => e.PayoutWithdrawalId == row.Id);
        Assert.Equal((SettlementEntryKind.PayoutOut, -26m, poolId), (entry.Kind, entry.Amount, entry.PoolId));

        var payout = setup.Gateway["p1"];
        Assert.Equal(PayoutState.Completed, payout.State);
        Assert.Equal((row.Id, "0xabc"), (PayoutProof.RowIdOf(payout.Proof), payout.Proof!.Value<string>("txId")));
        Assert.Equal(PayoutWithdrawals.CompletedMark, row.SyncedState);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task With_the_fee_out_of_the_amount_amount_and_fee_are_requested()
    {
        var setup = await SetupAsync("whitebit");
        var poolId = await AddPoolAsync(setup, 10m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        Assert.Equal((PayoutFeeMode.FromAmount, 26m, 10m), (started.Plan!.FeeMode, started.Plan.RequestAmount, started.Plan.PoolAmount));

        await PassAsync(setup);
        Assert.Equal(26m, Assert.Single(Withdrawals(setup)).Amount);

        var row = await RowAsync(started.RowId!);
        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        // The pool gave 10 of the 26 that left; all of it is booked out.
        var pool = await PoolAsync(poolId);
        Assert.Equal((0m, 0m), (pool.Available, pool.Reserved));
        await using var db = database.CreateContext();
        Assert.Equal(-10m, (await db.SettlementEntries.AsNoTracking().SingleAsync(e => e.PayoutWithdrawalId == row.Id)).Amount);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task An_exchange_whose_fee_mode_is_not_known_pays_no_payouts()
    {
        var setup = await SetupAsync("binance");
        var result = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Refused, result.Outcome);
        Assert.Equal(string.Format(PayoutPlanner.FeeModeUnknownText, "Binance"), result.Refusal);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task The_plan_refuses_decimals_minimums_and_networks_the_exchange_does_not_send()
    {
        var setup = await SetupAsync(configure: fake => fake.Offer("USDT", "bsc", "BSC", withdrawFee: 0.5m, withdrawMin: 1m));

        Assert.Equal(string.Format(PayoutPlanner.TooManyDecimalsText, "OKX", "USDT", "Tron (TRC20)", 2), (await StartAsync(setup, "decimals", 25.123m)).Refusal);
        Assert.StartsWith("OKX sends at least", (await StartAsync(setup, "small", 4m)).Refusal);

        // No stored precision: the plugin does not guess one.
        setup.Gateway.Put(Store, "bsc", "USDT", 25m, "bsc:0x52908400098527886E0F7030069857D2E4169EE7");
        var noPrecision = await setup.Payouts.StartAsync(Seen(setup, "bsc", 25m) with { Destination = "bsc:0x52908400098527886E0F7030069857D2E4169EE7" });
        Assert.StartsWith("OKX does not say how many decimals", noPrecision.Refusal);

        setup.Gateway.Put(Store, "ton", "USDT", 25m, "solana:abcdefabcdefabcdefabcdefabcdefabcdef");
        var noNetwork = await setup.Payouts.StartAsync(Seen(setup, "ton", 25m) with { Destination = "solana:abcdefabcdefabcdefabcdefabcdefabcdef" });
        Assert.StartsWith("OKX does not send USDT on", noNetwork.Refusal);

        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_fee_that_rose_before_sending_takes_the_withdrawal_back()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);

        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 2m, withdrawMin: 5m, withdrawPrecision: 2);
        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Equal(string.Format(PayoutPlanner.FeeRoseText, "1", "2"), row.Error);
        Assert.NotNull(row.FinishedAt);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        // The payout can be sent again.
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(setup.Gateway["p1"].Proof);
        Assert.Equal(PayoutWithdrawals.AwaitingPaymentMark, row.SyncedState);
        Assert.Null(await HolderAsync(setup));
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_lower_fee_on_top_is_fine_and_any_other_fee_out_of_the_amount_is_not()
    {
        var setup = await SetupAsync("okx");
        var started = await StartAsync(setup, "p1", 25m);
        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 0.5m, withdrawMin: 5m, withdrawPrecision: 2);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(started.RowId!)).State);

        var other = await SetupAsync("whitebit");
        started = await StartAsync(other, "p2", 25m);
        other.Account.Exchange.ClearNetworks();
        other.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 0.5m, withdrawMin: 5m, withdrawPrecision: 2);
        await PassAsync(other);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Equal(string.Format(PayoutPlanner.FeeChangedText, "1", "0.5"), row.Error);
        Assert.Empty(other.Money.Calls);
    }

    [Fact]
    public async Task What_the_ledger_claims_for_other_stores_is_not_paid_out()
    {
        var setup = await SetupAsync(balance: 60m);
        // Another store has 50 on the same exchange account.
        await AddPoolAsync(setup, 50m, storeId: "another-store");

        var refused = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Refused, refused.Outcome);
        Assert.StartsWith("OKX holds 60 USDT. This payout takes 26", refused.Refusal);
        Assert.Empty(await RowsAsync());

        // 10 are free: a payout of 9 and its fee of 1 fits.
        var fits = await StartAsync(setup, "p2", 9m);
        Assert.Equal(PayoutStartOutcome.Started, fits.Outcome);
        Assert.Equal(0m, fits.Plan!.PoolAmount);

        // The store's own pool pays for its payout, and for nothing of another store's.
        var poolId = await AddPoolAsync(setup, 8m);
        setup.Money.SetBalance("USDT", 68m);
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\"");
        setup.Gateway.Put(Store, "p3", "USDT", 17m, Destination);
        var own = await setup.Payouts.StartAsync(Seen(setup, "p3", 17m));
        Assert.Equal(PayoutStartOutcome.Started, own.Outcome);
        Assert.Equal((poolId, 8m), (own.Plan!.PoolId, own.Plan.PoolAmount));
    }

    [Fact]
    public async Task A_balance_below_the_ledger_pauses_the_account_when_the_worker_finds_it()
    {
        var setup = await SetupAsync(balance: 100m);
        var poolId = await AddPoolAsync(setup, 30m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);

        // Money left the account that the ledger knows nothing of.
        setup.Money.SetBalance("USDT", 20m);
        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal((30m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        await using var db = database.CreateContext();
        var pause = await db.SettlementPauses.AsNoTracking().SingleAsync();
        Assert.Equal((SettlementPauseData.AccountScope(setup.Account.AccountKey), SettlementPauseReason.BalanceLowerThanLedger), (pause.Scope, pause.Reason));

        // The store whose payout found it reads the figures and is pointed to the payout. Another store on
        // the same exchange account is stopped as well and told why, without that store's row or figures.
        const string other = "store-payout-other";
        await setup.Host.AddAccountAsync(other, setup.Account.View.Exchange, uid: setup.Account.Exchange.Uid);
        var overview = setup.Host.Get<BTCPayServer.Plugins.ExchangePay.Presenters.SettlementOverview>();
        var mine = Assert.Single((await overview.ReadPageAsync(Store)).Pauses);
        Assert.Equal(row.Id, mine.PayoutWithdrawalId);
        Assert.Contains("shows 20 USDT, the ledger expects at least", mine.Sentence);
        var theirs = Assert.Single((await overview.ReadPageAsync(other)).Pauses);
        Assert.Equal(pause.Id, theirs.Id);
        Assert.Null(theirs.PayoutWithdrawalId);
        Assert.StartsWith($"{setup.Account.View.ExchangeName} shows less USDT than the ledger expects for another store that uses this exchange account.",
            theirs.Sentence);
        Assert.DoesNotContain("20", theirs.Sentence);

        // Merely lacking free funds pauses nothing.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"SettlementPauses\"");
        setup.Money.SetBalance("USDT", 30m);
        var refused = await StartAsync(setup, "p2", 40m);
        Assert.Equal(PayoutStartOutcome.Refused, refused.Outcome);
        Assert.Empty(await db.SettlementPauses.AsNoTracking().ToListAsync());
    }

    // ---- The order of writes -------------------------------------------------------------------

    [Fact]
    public async Task The_request_leaves_only_after_the_row_is_sending_and_the_payout_is_in_progress()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        PayoutWithdrawalData? during = null;
        PayoutView? payoutDuring = null;
        string? holderDuring = null;
        setup.Money.BeforeAnswer = async _ =>
        {
            during = await RowAsync(started.RowId!);
            payoutDuring = setup.Gateway["p1"];
            holderDuring = await HolderAsync(setup);
        };

        await PassAsync(setup);

        // The pretend exchange checked, on a connection of its own, that the row was committed as Sending.
        Assert.Empty(setup.Money.Violations);
        Assert.Equal(PayoutWithdrawalState.Sending, during!.State);
        Assert.NotNull(during.RequestedAt);
        Assert.Equal(during.RequestedAt + MoneyRequests.LookupSpan, during.LookupUntil);
        Assert.Equal(1000m, during.BalanceBefore);
        Assert.Equal(PayoutState.InProgress, payoutDuring!.State);
        Assert.Equal(started.RowId, PayoutProof.RowIdOf(payoutDuring.Proof));
        Assert.Equal(AccountLimits.PayoutHolder(started.RowId!), holderDuring);
        // Tracking an accepted withdrawal needs no hold.
        Assert.Null(await HolderAsync(setup));

        // The request is in the log before it left, with the address cut and no memo.
        var log = setup.Host.Logs.Everything;
        Assert.Contains("asking okx to withdraw 25 USDT", log);
        Assert.Contains("TJRyWw...tDeC", log);
        Assert.DoesNotContain(TronAddress, log);
    }

    [Fact]
    public async Task A_payout_that_changed_in_BTCPay_before_sending_is_not_sent()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);

        setup.Gateway.Change("p1", p => p with { State = PayoutState.Cancelled, Proof = null });
        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, PayoutWithdrawals.PayoutChangedText), (row.State, row.Error));
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(100m, (await PoolAsync(poolId)).Available);
        Assert.Equal(PayoutState.Cancelled, setup.Gateway["p1"].State);
    }

    // ---- Outcomes ------------------------------------------------------------------------------

    [Fact]
    public async Task A_refusal_gives_the_reservation_back_and_the_payout_awaits_payment_again()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Refused);

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Refused, row.State);
        Assert.NotNull(row.FinishedAt);
        Assert.NotNull(row.Error);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(await HolderAsync(setup));
        await using var db = database.CreateContext();
        Assert.Empty(await db.SettlementEntries.AsNoTracking().Where(e => e.PayoutWithdrawalId == row.Id).ToListAsync());

        // The payout can be sent again, with a new row and a new client id.
        var again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        Assert.NotEqual(row.ClientId, (await RowAsync(again.RowId!)).ClientId);
    }

    [Fact]
    public async Task A_key_that_may_not_withdraw_is_marked_and_the_account_pays_nothing_more()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Refused with { Error = FakeMoneyDesk.Refusal(HttpStatusCode.Unauthorized, "50111", "Invalid API key.") });

        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Refused, (await RowAsync(started.RowId!)).State);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        await using var db = database.CreateContext();
        Assert.NotNull((await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == setup.Account.Id)).MoneyKeyRefusedAt);

        var refused = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal((PayoutStartOutcome.Refused, SettlementForwarding.KeyRefusedText), (refused.Outcome, refused.Refusal));
    }

    [Fact]
    public async Task A_withdrawal_that_fails_at_the_exchange_gives_everything_back()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(26m, (await PoolAsync(poolId)).Reserved);

        setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Failed);
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Failed, row.State);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Equal(PayoutWithdrawals.AwaitingPaymentMark, row.SyncedState);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_transaction_id_that_arrives_before_the_end_is_written_into_the_proof()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        setup.Money.Change(row.ClientId, r => r.TxId = "0xearly");
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, "0xearly"), (row.State, row.TxId));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal("0xearly", setup.Gateway["p1"].Proof!.Value<string>("txId"));
        Assert.NotNull(row.NextLookupAt);
    }

    [Fact]
    public async Task A_lost_answer_is_looked_up_by_client_id_and_found()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Lost);

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.ExternalId);
        // An unknown outcome keeps the hold, the reservation and the payout in progress.
        Assert.Equal(AccountLimits.PayoutHolder(row.Id), await HolderAsync(setup));
        Assert.Equal(26m, (await PoolAsync(poolId)).Reserved);
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.NotNull(row.ExternalId);
        Assert.Null(await HolderAsync(setup));
        // Sent once.
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
    }

    // ---- Never freed by the lists alone --------------------------------------------------------

    [Fact]
    public async Task A_withdrawal_no_lookup_finds_stays_unknown_and_is_never_sent_again()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(started.RowId!)).State);

        // Lookups over half an hour, none of which lists it.
        for (var i = 0; i < 8; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.FinishedAt);
        Assert.NotNull(row.AbsentSeenAt);
        Assert.True(PayoutWithdrawals.HasAbsenceEvidence(row));
        Assert.StartsWith("OKX did not list this withdrawal at ", row.Error);
        Assert.EndsWith(PayoutWithdrawals.BalanceNotLowerText, row.Error);
        Assert.Equal(AccountLimits.PayoutHolder(row.Id), await HolderAsync(setup));
        Assert.Equal((74m, 26m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(row.Id, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
        Assert.Single(setup.Money.Calls);
        Assert.True(setup.Money.LookupCalls >= 3);

        // Past the last lookup the row still waits for a person.
        await AgeAsync(TimeSpan.FromHours(30));
        await PassAsync(setup);
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.NextLookupAt);
        Assert.Single(setup.Money.Calls);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_lookup_that_throws_settles_nothing()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Lost);
        await PassAsync(setup);

        setup.Money.LookupError = new HttpRequestException("down");
        for (var i = 0; i < 4; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.AbsentSeenAt);
        Assert.False(PayoutWithdrawals.HasAbsenceEvidence(row));
        Assert.True(row.LookupCount > 0);
    }

    // ---- One request at a time per exchange account --------------------------------------------

    [Fact]
    public async Task A_second_payout_waits_while_the_first_ones_outcome_is_unknown()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(first.RowId!)).State);

        var second = await StartAsync(setup, "p2", 30m);
        Assert.Equal(PayoutStartOutcome.Started, second.Outcome);
        await PassAsync(setup);
        await PassAsync(setup);

        var waiting = await RowAsync(second.RowId!);
        Assert.Equal((PayoutWithdrawalState.Queued, PayoutWithdrawals.WaitsForHoldText), (waiting.State, waiting.Error));
        Assert.Single(setup.Money.Calls);
        Assert.Equal(AccountLimits.PayoutHolder(first.RowId!), await HolderAsync(setup));
    }

    [Fact]
    public async Task Payouts_of_one_account_are_sent_one_after_the_other()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        var second = await StartAsync(setup, "p2", 30m);

        await PassAsync(setup);
        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(first.RowId!)).State);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);
        Assert.Equal([25m, 30m], Withdrawals(setup).Select(r => r.Amount).ToArray());
        Assert.Empty(setup.Money.Violations);
    }

    // ---- Pauses and switches -------------------------------------------------------------------

    [Fact]
    public async Task A_pause_stops_what_was_not_sent_and_nothing_that_was()
    {
        var setup = await SetupAsync();
        var sent = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var queued = await StartAsync(setup, "p2", 30m);

        Assert.Null((await setup.Host.Get<SettlementDecisions>().PauseAsync(Store, User)).Refusal);
        await PassAsync(setup);

        var stopped = await RowAsync(queued.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, SettlementPlanner.PausedText), (stopped.State, stopped.Error));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p2"].State);
        Assert.Single(setup.Money.Calls);

        // The one that was sent is followed to its end.
        var row = await RowAsync(sent.RowId!);
        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx"; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(row.Id)).State);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);

        // And while paused nothing new is started.
        var refused = await StartAsync(setup, "p3", 10m);
        Assert.Equal((PayoutStartOutcome.Refused, SettlementPlanner.PausedText), (refused.Outcome, refused.Refusal));
    }

    [Fact]
    public async Task Switching_the_account_off_stops_what_was_queued()
    {
        var setup = await SetupAsync();
        var queued = await StartAsync(setup, "p1", 25m);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = false WHERE \"Id\" = '{setup.Account.Id}'");

        await PassAsync(setup);

        var row = await RowAsync(queued.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, PayoutPlanner.MayNotPayText), (row.State, row.Error));
        Assert.Empty(setup.Money.Calls);
    }

    // ---- Crashes -------------------------------------------------------------------------------

    [Fact]
    public async Task A_row_the_page_left_unfinished_is_queued_or_taken_back_by_what_BTCPay_says()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var first = await StartAsync(setup, "p1", 25m);
        var second = await StartAsync(setup, "p2", 30m);
        // The page stopped between its two steps: for the first before the mark, for the second after it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"State\" = 'Created', \"SyncedState\" = NULL, \"NextLookupAt\" = NULL");
        setup.Gateway.Change("p1", p => p with { State = PayoutState.AwaitingPayment, Proof = null });

        // Inside the minute the worker leaves both alone.
        await PassAsync(setup);
        Assert.All(await RowsAsync(), r => Assert.Equal(PayoutWithdrawalState.Created, r.State));
        Assert.Empty(setup.Money.Calls);

        await AgeAsync(TimeSpan.FromSeconds(61));
        await PassAsync(setup);

        var takenBack = await RowAsync(first.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, PayoutWithdrawals.StalledText), (takenBack.State, takenBack.Error));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        var queued = await RowAsync(second.RowId!);
        Assert.Contains(queued.State, new[] { PayoutWithdrawalState.Queued, PayoutWithdrawalState.Accepted });
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);
        Assert.Equal(30m, Assert.Single(Withdrawals(setup)).Amount);
        Assert.Equal((69m, 31m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_row_found_sending_becomes_unknown_and_is_never_sent()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        // A process wrote Sending and died before or after the call: nobody can tell which.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"State\" = 'Sending', \"RequestedAt\" = now(), \"LookupUntil\" = now() + interval '23 hours', " +
            "\"BalanceBefore\" = 1000, \"NextLookupAt\" = NULL, \"LeaseOwner\" = 'a-dead-process', \"LeaseUntil\" = now() - interval '1 second'");

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.Unknown, MoneyRequests.TakenOverText), (row.State, row.Error));
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
    }

    [Fact]
    public async Task A_row_another_process_holds_is_left_alone()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"LeaseOwner\" = 'another-process', \"LeaseUntil\" = now() + interval '1 minute'");

        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Queued, (await RowAsync(started.RowId!)).State);
        Assert.Empty(setup.Money.Calls);

        // A second server process sends it once the lease ran out; the first never does.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"LeaseUntil\" = now() - interval '1 second'");
        var fork = setup.Host.Fork();
        await fork.Get<SettlementWorker>().PassAsync();
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(started.RowId!)).State);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
    }

    // ---- BTCPay and the plugin disagree --------------------------------------------------------

    [Fact]
    public async Task A_payout_set_back_while_its_withdrawal_is_on_its_way_is_in_progress_again()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);

        setup.Gateway.Change("p1", p => p with { State = PayoutState.AwaitingPayment, Proof = null });
        await PassAsync(setup);

        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(started.RowId, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(started.RowId!)).State);

        // In progress with somebody else's proof: the same.
        setup.Gateway.Change("p1", p => p with { Proof = PayoutProof.ToJson("somebody-else", null) });
        await PassAsync(setup);
        Assert.Equal(started.RowId, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
    }

    [Fact]
    public async Task A_payout_completed_elsewhere_is_tracked_on_and_a_failure_is_listed()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        setup.Gateway.Change("p1", p => p with { State = PayoutState.Completed });
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, PayoutWithdrawals.CompletedMark), (row.State, row.SyncedState));
        var marks = setup.Gateway.Marks.Count;
        await PassAsync(setup);
        // Noted once; BTCPay is not asked to change what it will not change.
        Assert.Equal(marks, setup.Gateway.Marks.Count);

        setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Failed);
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        // "BTCPay says completed; the withdrawal failed": the row says both.
        Assert.Equal((PayoutWithdrawalState.Failed, PayoutWithdrawals.CompletedMark), (row.State, row.SyncedState));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal(100m, (await PoolAsync(poolId)).Available);
        Assert.Contains(setup.Host.Logs.At(LogLevel.Error), l => l.Everything.Contains("is completed in BTCPay") && l.Everything.Contains("failed"));
    }

    [Fact]
    public async Task A_payout_cancelled_in_BTCPay_after_it_was_sent_is_listed_and_still_booked()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        setup.Gateway.Change("p1", p => p with { State = PayoutState.Cancelled, Proof = null });
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, PayoutWithdrawals.CancelledMark), (row.State, row.SyncedState));

        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx"; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        // "Paid from the account, cancelled in BTCPay": the money left, and the ledger says so.
        Assert.Equal((PayoutWithdrawalState.Completed, PayoutWithdrawals.CancelledMark), (row.State, row.SyncedState));
        Assert.Equal(PayoutState.Cancelled, setup.Gateway["p1"].State);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Contains(setup.Host.Logs.At(LogLevel.Error), l => l.Everything.Contains("is cancelled in BTCPay"));
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_queued_row_whose_payout_is_no_longer_its_own_is_taken_back()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        // The row waits (another process holds it), and the payout is set back meanwhile.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"LeaseOwner\" = 'another-process', \"LeaseUntil\" = now() + interval '1 minute'");
        setup.Gateway.Change("p1", p => p with { State = PayoutState.AwaitingPayment, Proof = null });

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, PayoutWithdrawals.PayoutChangedText), (row.State, row.Error));
        Assert.Equal(100m, (await PoolAsync(poolId)).Available);
        Assert.Empty(setup.Money.Calls);
        // Nothing is written to a payout that does not carry the row's proof.
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Equal(PayoutWithdrawals.NotOursMark, row.SyncedState);
        var marks = setup.Gateway.Marks.Count;
        await PassAsync(setup);
        Assert.Equal(marks, setup.Gateway.Marks.Count);
    }

    [Fact]
    public async Task An_ended_row_never_sets_back_a_payout_another_row_pays()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Refused);
        await PassAsync(setup);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);

        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);

        // The first row is looked at again, as after a crash: the payout is the second row's now.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"SyncedState\" = NULL WHERE \"Id\" = '{first.RowId}'");
        await PassAsync(setup);

        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(second.RowId, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
        Assert.Equal(PayoutWithdrawals.NotOursMark, (await RowAsync(first.RowId!)).SyncedState);
    }

    [Fact]
    public async Task A_mark_that_did_not_reach_BTCPay_is_written_at_the_next_pass()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx"; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);

        // As if the process had died between the row's end and the mark.
        setup.Gateway.Change("p1", p => p with { State = PayoutState.InProgress, Proof = PayoutProof.ToJson(row.Id, null) });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"SyncedState\" = 'InProgress'");
        await PassAsync(setup);

        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal("tx", setup.Gateway["p1"].Proof!.Value<string>("txId"));
        Assert.Equal(PayoutWithdrawals.CompletedMark, (await RowAsync(row.Id)).SyncedState);
    }

    // ---- An earlier withdrawal that was settled as not sent ------------------------------------

    [Fact]
    public async Task After_a_withdrawal_settled_as_not_sent_send_asks_for_the_look_at_the_history()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"State\" = 'NotSent', \"FinishedAt\" = now(), \"NextLookupAt\" = NULL, \"SyncedState\" = 'AwaitingPayment'");
        setup.Gateway.Change("p1", p => p with { State = PayoutState.AwaitingPayment, Proof = null });

        var asked = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal((PayoutStartOutcome.HistoryNotLookedAt, "OKX"), (asked.Outcome, asked.HistoryOf));
        Assert.Single(await RowsAsync());

        var started = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        Assert.NotEqual(first.RowId, started.RowId);
    }

    // ---- The account under an open withdrawal --------------------------------------------------

    [Fact]
    public async Task An_account_cannot_be_removed_while_a_withdrawal_of_it_is_not_ended()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(started.RowId!)).State);

        var refused = await setup.Host.Accounts.DeleteAsync(Store, setup.Account.Id);
        Assert.False(refused.Ok);
    }
}
