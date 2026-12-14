using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the database refuses in the tables of settlement and payouts, whatever the code does. Every test
/// tries the forbidden insert or update itself and looks at which constraint said no.
/// </summary>
public sealed class SettlementTablesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private static readonly SettlementRunState[] OpenRunStates =
        [SettlementRunState.AwaitingApproval, SettlementRunState.Ready, SettlementRunState.Running, SettlementRunState.NeedsPerson];

    private static readonly SettlementRunState[] EndedRunStates =
        [SettlementRunState.Done, SettlementRunState.Failed, SettlementRunState.Cancelled];

    private static readonly PayoutWithdrawalState[] PayoutStatesThatMayHaveMovedMoney =
    [
        PayoutWithdrawalState.Created, PayoutWithdrawalState.Queued, PayoutWithdrawalState.Sending,
        PayoutWithdrawalState.Accepted, PayoutWithdrawalState.Unknown, PayoutWithdrawalState.Completed
    ];

    private static readonly PayoutWithdrawalState[] PayoutStatesThatMovedNothing =
    [
        PayoutWithdrawalState.Refused, PayoutWithdrawalState.Failed, PayoutWithdrawalState.NotSent,
        PayoutWithdrawalState.TakenBack, PayoutWithdrawalState.Duplicate
    ];

    [Fact]
    public async Task A_store_has_one_pool_per_exchange_account_and_asset()
    {
        await database.ResetAsync();
        await SaveAsync(Pool("p1"));

        var refused = await RefusedAsync(Pool("p2"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.PoolIndex, refused.ConstraintName);

        // Another store, another exchange account and another asset each have a pool of their own.
        await SaveAsync(Pool("p3", store: "other"), Pool("p4", accountKey: "binance:2"), Pool("p5", asset: "ETH"));
    }

    [Theory]
    [InlineData("Available")]
    [InlineData("Reserved")]
    [InlineData("Shortfall")]
    public async Task No_figure_of_a_pool_goes_below_zero(string column)
    {
        await database.ResetAsync();
        var pool = Pool("p1");
        typeof(SettlementPoolData).GetProperty(column)!.SetValue(pool, -0.00000001m);
        var refused = await RefusedAsync(pool);
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.PoolNotNegativeCheck, refused.ConstraintName);

        // The same for a row that is there: a run that takes more than the pool has changes nothing.
        pool = Pool("p1");
        typeof(SettlementPoolData).GetProperty(column)!.SetValue(pool, 1m);
        await SaveAsync(pool);
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"{column}\" = \"{column}\" - 1.5 WHERE \"Id\" = 'p1'"));
        Assert.Equal(ExchangePayDbContext.PoolNotNegativeCheck, refused.ConstraintName);
        Assert.Equal(1m, await database.ScalarAsync<decimal>($"SELECT \"{column}\" FROM \"{Schema}\".\"SettlementPools\" WHERE \"Id\" = 'p1'"));
    }

    [Fact]
    public async Task A_pool_is_never_in_credit_and_short_at_once()
    {
        await database.ResetAsync();
        var refused = await RefusedAsync(Pool("p1", available: 1m, shortfall: 0.5m));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.PoolAvailableOrShortfallCheck, refused.ConstraintName);

        await SaveAsync(Pool("p1", available: 1m), Pool("p2", asset: "ETH", shortfall: 1m), Pool("p3", asset: "LTC"));

        // Crediting a pool that is short without paying the shortfall down first is refused.
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Available\" = 2 WHERE \"Id\" = 'p2'"));
        Assert.Equal(ExchangePayDbContext.PoolAvailableOrShortfallCheck, refused.ConstraintName);
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementPools\" SET \"Shortfall\" = 0.1 WHERE \"Id\" = 'p1'"));
        Assert.Equal(ExchangePayDbContext.PoolAvailableOrShortfallCheck, refused.ConstraintName);
    }

    [Fact]
    public async Task A_step_is_booked_once_per_kind_of_entry()
    {
        await database.ResetAsync();
        // A sale books what it sold, what it got and its fee: three kinds for one step.
        await SaveAsync(
            Entry(SettlementEntryKind.SaleOut, -1m, stepId: "s1"),
            Entry(SettlementEntryKind.SaleIn, 60000m, stepId: "s1"),
            Entry(SettlementEntryKind.Fee, -0.001m, stepId: "s1"));

        // Booking the same result a second time, by a second process or after a crash, is refused.
        var refused = await RefusedAsync(Entry(SettlementEntryKind.SaleIn, 60000m, stepId: "s1"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.StepEntryIndex, refused.ConstraintName);

        await SaveAsync(Entry(SettlementEntryKind.SaleIn, 60000m, stepId: "s2"));
        Assert.Equal(4L, await CountAsync("SettlementEntries"));
    }

    [Fact]
    public async Task A_payout_withdrawal_is_booked_once()
    {
        await database.ResetAsync();
        await SaveAsync(Entry(SettlementEntryKind.PayoutOut, -5m, payoutWithdrawalId: "w1"));

        var refused = await RefusedAsync(Entry(SettlementEntryKind.PayoutOut, -5m, payoutWithdrawalId: "w1"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.PayoutEntryIndex, refused.ConstraintName);

        await SaveAsync(Entry(SettlementEntryKind.PayoutOut, -5m, payoutWithdrawalId: "w2"));
    }

    [Fact]
    public async Task A_deposit_can_be_credited_reversed_and_credited_again()
    {
        // Those two indexes hold only entries of steps and payouts. That a deposit is not in a pool twice
        // is kept by the mark on its own row, so its entries may repeat.
        await database.ResetAsync();
        await SaveAsync(
            Entry(SettlementEntryKind.DepositCredit, 1m, depositRowId: "d1"),
            Entry(SettlementEntryKind.DepositReversal, -1m, depositRowId: "d1"),
            Entry(SettlementEntryKind.DepositCredit, 1m, depositRowId: "d1"));

        await using var db = database.CreateContext();
        var ids = await db.SettlementEntries.AsNoTracking().OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Select(e => e.Id).ToListAsync();
        // The database numbers the entries, so a pool's ledger can be read in the order it was written.
        Assert.Equal(3, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(id > 0));
        Assert.Equal("YES", await database.ScalarAsync<string>(
            $"SELECT is_identity FROM information_schema.columns WHERE table_schema = '{Schema}' AND table_name = 'SettlementEntries' AND column_name = 'Id'"));
    }

    [Fact]
    public async Task A_ledger_entry_is_never_changed_or_deleted()
    {
        await database.ResetAsync();
        await SaveAsync(Entry(SettlementEntryKind.DepositCredit, 1m, depositRowId: "d1"));

        var refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementEntries\" SET \"Amount\" = 2"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"DELETE FROM \"{Schema}\".\"SettlementEntries\""));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);

        // The same through the model, the way a service would do it by mistake.
        await using (var db = database.CreateContext())
        {
            var entry = await db.SettlementEntries.SingleAsync();
            entry.Note = "changed";
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.RestrictViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        Assert.Equal(1m, await database.ScalarAsync<decimal>($"SELECT sum(\"Amount\") FROM \"{Schema}\".\"SettlementEntries\""));
    }

    [Fact]
    public async Task A_decision_is_never_changed_or_deleted()
    {
        await database.ResetAsync();
        await SaveAsync(new DecisionData { Id = "c1", StoreId = "store", UserId = "user", At = TestHost.Start, Action = "TakeOutOfPool", PoolId = "pool", Details = "{\"amount\": \"1\"}", Note = "moved by hand" });

        var refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"ExchangePayDecisions\" SET \"UserId\" = 'somebody else'"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"DELETE FROM \"{Schema}\".\"ExchangePayDecisions\""));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);

        await using var db = database.CreateContext();
        var decision = await db.Decisions.AsNoTracking().SingleAsync();
        Assert.Equal("user", decision.UserId);
        Assert.Equal("{\"amount\": \"1\"}", decision.Details);
    }

    [Fact]
    public async Task A_pool_has_one_run_that_has_not_ended()
    {
        await database.ResetAsync();
        foreach (var first in OpenRunStates)
        {
            var pool = "pool-" + first;
            await SaveAsync(Run($"{first}-open", pool, first));
            foreach (var second in OpenRunStates)
            {
                var refused = await RefusedAsync(Run($"{first}-{second}", pool, second));
                Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
                Assert.Equal(ExchangePayDbContext.OpenRunIndex, refused.ConstraintName);
            }
            // Runs that have ended stay beside it for good, as the merchant's record.
            await SaveAsync(EndedRunStates.Select(ended => Run($"{first}-{ended}", pool, ended)).ToArray<object>());
        }

        // An ended run cannot be opened again while the pool has another open run.
        var back = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementRuns\" SET \"State\" = 'Running' WHERE \"Id\" = 'Ready-Done'"));
        Assert.Equal(ExchangePayDbContext.OpenRunIndex, back.ConstraintName);

        // Once the open run has ended, the pool takes the next one.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"SettlementRuns\" SET \"State\" = 'Done' WHERE \"Id\" = 'Ready-open'");
        await SaveAsync(Run("next", "pool-Ready", SettlementRunState.Ready));
    }

    [Fact]
    public async Task A_deposit_at_the_main_account_is_the_arrival_of_one_run()
    {
        await database.ResetAsync();
        await SaveAsync(Run("r1", "p1", SettlementRunState.Done, destination: "dest", arrival: "x1"));

        var refused = await RefusedAsync(Run("r2", "p2", SettlementRunState.Done, destination: "dest", arrival: "x1"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.ArrivalIndex, refused.ConstraintName);

        // The same for a run that is already there and waits for its arrival.
        await SaveAsync(Run("r3", "p3", SettlementRunState.Done, destination: "dest"));
        refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"SettlementRuns\" SET \"ArrivalDepositId\" = 'x1' WHERE \"Id\" = 'r3'"));
        Assert.Equal(ExchangePayDbContext.ArrivalIndex, refused.ConstraintName);

        // Another deposit at the same destination, the same id at another destination, and runs without
        // an arrival are all fine.
        await SaveAsync(
            Run("r4", "p4", SettlementRunState.Done, destination: "dest", arrival: "x2"),
            Run("r5", "p5", SettlementRunState.Done, destination: "other", arrival: "x1"),
            Run("r6", "p6", SettlementRunState.Done, destination: "dest"));
    }

    [Fact]
    public async Task A_place_in_a_run_and_a_client_id_are_given_once()
    {
        await database.ResetAsync();
        await SaveAsync(Step("s1", "run", 1, "epaaaaaaaa0000000000000000000001"));

        var refused = await RefusedAsync(Step("s2", "run", 1, "epaaaaaaaa0000000000000000000002"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.StepSeqIndex, refused.ConstraintName);

        // A client id names one request for good, also in another run.
        refused = await RefusedAsync(Step("s3", "other", 1, "epaaaaaaaa0000000000000000000001"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.StepClientIdIndex, refused.ConstraintName);

        await SaveAsync(Step("s4", "run", 2, "epaaaaaaaa0000000000000000000003"));
    }

    [Fact]
    public async Task A_store_has_one_current_destination_per_main_account_asset_and_network()
    {
        await database.ResetAsync();
        await SaveAsync(Destination("d1"));

        var refused = await RefusedAsync(Destination("d2"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.CurrentDestinationIndex, refused.ConstraintName);

        // A replaced row stays as a record, and its place is free for the new address.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"SettlementDestinations\" SET \"ReplacedAt\" = now() WHERE \"Id\" = 'd1'");
        await SaveAsync(Destination("d2"), Destination("d3", network: "ethereum"));
        Assert.Equal(3L, await CountAsync("SettlementDestinations"));
    }

    [Fact]
    public async Task A_scope_has_one_open_pause_per_reason()
    {
        await database.ResetAsync();
        await SaveAsync(Pause("p1", "account:binance:1", SettlementPauseReason.LateResult));

        var refused = await RefusedAsync(Pause("p2", "account:binance:1", SettlementPauseReason.LateResult));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.OpenPauseIndex, refused.ConstraintName);

        await SaveAsync(
            Pause("p3", "account:binance:1", SettlementPauseReason.PriceFarOff),
            Pause("p4", "store:store", SettlementPauseReason.LateResult));
        // A lifted pause is history; the same reason can stop the same scope again.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"SettlementPauses\" SET \"LiftedAt\" = now(), \"LiftedBy\" = 'user' WHERE \"Id\" = 'p1'");
        await SaveAsync(Pause("p2", "account:binance:1", SettlementPauseReason.LateResult));
    }

    [Fact]
    public async Task A_payout_has_one_withdrawal_that_may_have_moved_money()
    {
        await database.ResetAsync();
        foreach (var first in PayoutStatesThatMayHaveMovedMoney)
        {
            var payout = "payout-" + first;
            await SaveAsync(Withdrawal($"{first}-first", payout, first));
            foreach (var second in PayoutStatesThatMayHaveMovedMoney)
            {
                var refused = await RefusedAsync(Withdrawal($"{first}-{second}", payout, second));
                Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
                Assert.Equal(ExchangePayDbContext.OpenPayoutIndex, refused.ConstraintName);
            }
        }
        Assert.Equal((long)PayoutStatesThatMayHaveMovedMoney.Length, await CountAsync("PayoutWithdrawals"));
    }

    [Fact]
    public async Task A_payout_gets_a_new_withdrawal_only_after_rows_that_moved_nothing()
    {
        await database.ResetAsync();
        // Every way a row can end without anything leaving the account, all for one payout.
        await SaveAsync(PayoutStatesThatMovedNothing.Select(state => Withdrawal("old-" + state, "payout", state)).ToArray<object>());
        await SaveAsync(Withdrawal("new", "payout", PayoutWithdrawalState.Sending));

        // A row that was settled as "not sent" and turns up at the exchange after all cannot become a
        // live withdrawal beside the newer one: the database refuses it, and the row becomes a Duplicate.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"PayoutWithdrawals\" SET \"State\" = 'Accepted' WHERE \"Id\" = 'old-NotSent'"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.OpenPayoutIndex, refused.ConstraintName);
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"PayoutWithdrawals\" SET \"State\" = 'Duplicate' WHERE \"Id\" = 'old-NotSent'");

        // Once the newer row failed, the payout can be sent again.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"PayoutWithdrawals\" SET \"State\" = 'Failed' WHERE \"Id\" = 'new'");
        await SaveAsync(Withdrawal("newer", "payout", PayoutWithdrawalState.Created));
    }

    [Fact]
    public async Task A_client_id_of_a_payout_withdrawal_is_given_once()
    {
        await database.ResetAsync();
        await SaveAsync(Withdrawal("w1", "payout-1", PayoutWithdrawalState.Refused, clientId: "epaaaaaaaa0000000000000000000001"));

        // Also for another payout, and also after the first row ended.
        var refused = await RefusedAsync(Withdrawal("w2", "payout-2", PayoutWithdrawalState.Created, clientId: "epaaaaaaaa0000000000000000000001"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.PayoutClientIdIndex, refused.ConstraintName);
    }

    [Fact]
    public async Task An_exchange_account_has_one_row_of_limits()
    {
        await database.ResetAsync();
        await SaveAsync(new ExchangeAccountLimitData { HoldKey = "kraken:*", Backoff = TimeSpan.FromSeconds(60) });

        var refused = await RefusedAsync(new ExchangeAccountLimitData { HoldKey = "kraken:*" });
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal("PK_ExchangeAccountLimits", refused.ConstraintName);
    }

    [Fact]
    public async Task Enums_amounts_and_waits_of_the_new_tables_survive_a_round_trip()
    {
        await database.ResetAsync();
        var step = Step("s1", "r1", 1, "epaaaaaaaa0000000000000000000001");
        step.Kind = SettlementStepKind.TransferToTrading;
        step.State = SettlementStepState.Unknown;
        step.FromWallet = WalletKind.Funding;
        step.ToWallet = WalletKind.Trading;
        step.Amount = 0.123456789012345678m;
        var run = Run("r1", "p1", SettlementRunState.NeedsPerson);
        run.Kind = SettlementRunKind.Forward;
        run.ArrivalState = ArrivalState.Overdue;
        var withdrawal = Withdrawal("w1", "payout", PayoutWithdrawalState.TakenBack);
        withdrawal.FeeMode = PayoutFeeMode.FromAmount;
        await SaveAsync(
            step, run, withdrawal,
            Entry(SettlementEntryKind.WithdrawFee, -0.000000000000000001m, stepId: "s1"),
            Pause("pause", "store:store", SettlementPauseReason.BalanceLowerThanLedger),
            new ExchangeAccountLimitData { HoldKey = "binance:1", HeldBy = "run:r1", HeldSince = TestHost.Start, Backoff = TimeSpan.FromMinutes(15) });

        await using (var db = database.CreateContext())
        {
            var readStep = await db.SettlementSteps.AsNoTracking().SingleAsync();
            Assert.Equal(SettlementStepKind.TransferToTrading, readStep.Kind);
            Assert.Equal(SettlementStepState.Unknown, readStep.State);
            Assert.Equal(WalletKind.Funding, readStep.FromWallet);
            Assert.Equal(WalletKind.Trading, readStep.ToWallet);
            Assert.Equal(0.123456789012345678m, readStep.Amount);
            Assert.Null(readStep.RequestedAt);
            var readRun = await db.SettlementRuns.AsNoTracking().SingleAsync();
            Assert.Equal(SettlementRunKind.Forward, readRun.Kind);
            Assert.Equal(SettlementRunState.NeedsPerson, readRun.State);
            Assert.Equal(ArrivalState.Overdue, readRun.ArrivalState);
            var readWithdrawal = await db.PayoutWithdrawals.AsNoTracking().SingleAsync();
            Assert.Equal(PayoutFeeMode.FromAmount, readWithdrawal.FeeMode);
            Assert.Equal(PayoutWithdrawalState.TakenBack, readWithdrawal.State);
            Assert.Equal(-0.000000000000000001m, (await db.SettlementEntries.AsNoTracking().SingleAsync()).Amount);
            Assert.Equal(SettlementPauseReason.BalanceLowerThanLedger, (await db.SettlementPauses.AsNoTracking().SingleAsync()).Reason);
            var limit = await db.ExchangeAccountLimits.AsNoTracking().SingleAsync();
            Assert.Equal(TimeSpan.FromMinutes(15), limit.Backoff);
            Assert.Equal(TestHost.Start, limit.HeldSince);
        }

        // Stored under their names, which is what the conditions of the indexes compare with.
        Assert.Equal("NeedsPerson", await database.ScalarAsync<string>($"SELECT \"State\" FROM \"{Schema}\".\"SettlementRuns\""));
        Assert.Equal("Overdue", await database.ScalarAsync<string>($"SELECT \"ArrivalState\" FROM \"{Schema}\".\"SettlementRuns\""));
        Assert.Equal("TakenBack", await database.ScalarAsync<string>($"SELECT \"State\" FROM \"{Schema}\".\"PayoutWithdrawals\""));
        Assert.Equal("WithdrawFee", await database.ScalarAsync<string>($"SELECT \"Kind\" FROM \"{Schema}\".\"SettlementEntries\""));
        Assert.Equal("Funding", await database.ScalarAsync<string>($"SELECT \"FromWallet\" FROM \"{Schema}\".\"SettlementSteps\""));
    }

    private async Task SaveAsync(params object[] rows)
    {
        await using var db = database.CreateContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    /// <summary>Tries to store the rows and gives back what PostgreSQL said when it refused them.</summary>
    private async Task<PostgresException> RefusedAsync(params object[] rows)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(rows));
        return Assert.IsType<PostgresException>(error.InnerException);
    }

    private Task<long> CountAsync(string table) => database.ScalarAsync<long>($"SELECT count(*) FROM \"{Schema}\".\"{table}\"");

    private static SettlementPoolData Pool(
        string id, string store = "store", string accountKey = "binance:1", string asset = "BTC", decimal available = 0m, decimal shortfall = 0m) => new()
    {
        Id = id,
        StoreId = store,
        AccountKey = accountKey,
        Asset = asset,
        Available = available,
        Shortfall = shortfall,
        UpdatedAt = TestHost.Start
    };

    private static SettlementEntryData Entry(
        SettlementEntryKind kind, decimal amount, string? stepId = null, string? payoutWithdrawalId = null, string? depositRowId = null) => new()
    {
        PoolId = "pool",
        Kind = kind,
        Amount = amount,
        StepId = stepId,
        PayoutWithdrawalId = payoutWithdrawalId,
        DepositRowId = depositRowId,
        CreatedAt = TestHost.Start
    };

    private static SettlementRunData Run(string id, string pool, SettlementRunState state, string? destination = null, string? arrival = null) => new()
    {
        Id = id,
        StoreId = "store",
        AccountId = "account",
        AccountKey = "binance:1",
        HoldKey = "binance:1",
        Kind = SettlementRunKind.Convert,
        Asset = "BTC",
        TargetAsset = "USDT",
        PoolId = pool,
        Amount = 1m,
        ReservedAmount = 1m,
        State = state,
        DestinationId = destination,
        ArrivalDepositId = arrival,
        ArrivalState = arrival is null ? ArrivalState.None : ArrivalState.Arrived,
        CreatedAt = TestHost.Start,
        UpdatedAt = TestHost.Start
    };

    private static SettlementStepData Step(string id, string run, int seq, string clientId) => new()
    {
        Id = id,
        RunId = run,
        Seq = seq,
        Kind = SettlementStepKind.Sell,
        ClientId = clientId,
        Asset = "BTC",
        Amount = 1m,
        Market = "BTC/USDT",
        State = SettlementStepState.Planned,
        CreatedAt = TestHost.Start,
        UpdatedAt = TestHost.Start
    };

    private static SettlementDestinationData Destination(string id, string network = "tron") => new()
    {
        Id = id,
        StoreId = "store",
        MainAccountId = "main",
        MainAccountKey = "okx:9",
        Asset = "USDT",
        NetworkId = network,
        Chain = "USDT-" + network,
        Address = "address-of-" + id,
        ReadAt = TestHost.Start
    };

    private static SettlementPauseData Pause(string id, string scope, SettlementPauseReason reason) => new()
    {
        Id = id,
        Scope = scope,
        Reason = reason,
        Detail = "figures",
        CreatedAt = TestHost.Start
    };

    private static PayoutWithdrawalData Withdrawal(string id, string payout, PayoutWithdrawalState state, string? clientId = null) => new()
    {
        Id = id,
        PayoutId = payout,
        StoreId = "store",
        AccountId = "account",
        AccountKey = "binance:1",
        HoldKey = "binance:1",
        Asset = "USDT",
        NetworkId = "tron",
        Chain = "TRX",
        Address = "address",
        PayoutAmount = 5m,
        RequestAmount = 5m,
        ConfirmedFee = 1m,
        FeeMode = PayoutFeeMode.OnTop,
        // Unique by itself, so only the test that wants a repeated client id gets one.
        ClientId = clientId ?? "ep" + Guid.NewGuid().ToString("N")[..30],
        PoolAmount = 0m,
        State = state,
        StartedBy = "user",
        CreatedAt = TestHost.Start,
        UpdatedAt = TestHost.Start
    };
}
