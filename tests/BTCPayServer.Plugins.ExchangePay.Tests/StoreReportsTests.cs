using System.Globalization;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Reporting;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The plugin's reports on BTCPay Server's page "Reports": the deposits, the settlement runs that ended and
/// the payout withdrawals that ended, of one store between two times, and who is shown their rows.
/// </summary>
public sealed class StoreReportsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-reports";
    private const string Other = "store-reports-other";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string User = "user-reports";
    private const string Address = "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE";
    private static readonly DateTimeOffset From = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2026, 2, 8, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A store with two exchange accounts, another store with one, and a request with the permissions a test grants.</summary>
    private sealed record World(TestHost Host, TestAccount Main, TestAccount Second, TestAccount Foreign, GrantedPermissions Granted)
    {
        private IDbContextFactory<ExchangePayDbContext> Db => Host.Get<IDbContextFactory<ExchangePayDbContext>>();
        private RemovalState Removal => Host.Get<RemovalState>();

        public StoreReport Report(Type report, IHttpContextAccessor? request = null, IDbContextFactory<ExchangePayDbContext>? db = null) =>
            (StoreReport)Activator.CreateInstance(report, db ?? Db, Removal, request ?? Granted.Request(), Host.Logs.For<StoreReport>())!;

        public DepositsReport Deposits => (DepositsReport)Report(typeof(DepositsReport));
        public SettlementRunsReport Runs => (SettlementRunsReport)Report(typeof(SettlementRunsReport));
        public PayoutWithdrawalsReport Payouts => (PayoutWithdrawalsReport)Report(typeof(PayoutWithdrawalsReport));
    }

    /// <param name="granted">What the request may do; left out, everything the three reports ask for in the store.</param>
    private async Task<World> WorldAsync(params (string Store, string Policy)[]? granted)
    {
        var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Other });
        var main = await host.AddAccountAsync(Store, "okx", label: "Main account");
        var second = await host.AddAccountAsync(Store, label: "Second account");
        var foreign = await host.AddAccountAsync(Other, "okx", label: "Somebody else's");
        granted = granted is { Length: > 0 } ? granted : [(Store, Policies.CanModifyStoreSettings), (Store, Policies.CanManagePayouts)];
        return new World(host, main, second, foreign, new GrantedPermissions(granted));
    }

    private static async Task<QueryContext> AskAsync(ReportProvider report, string store = Store, DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        var context = new QueryContext(store, from ?? From, to ?? To);
        await report.Query(context, CancellationToken.None);
        return context;
    }

    /// <summary>A row of a report as text, cell by cell: a time to the second, an amount as the page is sent it.</summary>
    private static string?[] Cells(IList<object?> row) => row.Select(cell => cell switch
    {
        null => null,
        DateTimeOffset time => time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        JObject amount => amount.ToString(Formatting.None),
        bool flag => flag ? "yes" : "no",
        string text => text,
        _ => throw new InvalidOperationException($"A cell of a report holds a {cell.GetType().Name}.")
    }).ToArray();

    private static string Time(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Money(string value, int decimals) => $"{{\"v\":\"{value}\",\"d\":{decimals}}}";

    private static string[] Columns(QueryContext context) => context.ViewDefinition!.Fields.Select(f => $"{f.Name}:{f.Type}").ToArray();

    private static void SameRows(string?[][] expected, QueryContext context)
    {
        var rows = context.Data.Select(Cells).ToArray();
        Assert.Equal(expected.Length, rows.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], rows[i]);
        // Every row has a cell for every column.
        Assert.All(context.Data, row => Assert.Equal(context.ViewDefinition!.Fields.Count, row.Count));
    }

    // ---- The deposits -----------------------------------------------------------------------------------

    private static DepositData Deposit(string accountId, string accountKey, string id, DateTimeOffset seen, decimal amount, Action<DepositData>? change = null)
    {
        var row = new DepositData
        {
            Id = "row-" + id, AccountId = accountId, AccountKey = accountKey, DepositId = id, Asset = "USDT", NetworkId = "tron", Chain = "TRX",
            Amount = amount, State = DepositState.Settled, RawStatus = "ok", TxId = "tx-" + id, Timestamp = seen.AddMinutes(-2), FirstSeen = seen,
            LastSeen = seen, Attribution = AttributionKind.Unmatched, Reason = "Nobody waited."
        };
        change?.Invoke(row);
        return row;
    }

    private static DepositData Deposit(TestAccount account, string id, DateTimeOffset seen, decimal amount, Action<DepositData>? change = null) =>
        Deposit(account.Id, account.AccountKey, id, seen, amount, change);

    /// <summary>Makes a deposit one that was credited to an invoice of a store.</summary>
    private static Action<DepositData> PaidTo(string invoiceId, string store = Store) => row =>
    {
        row.StoreId = store;
        row.InvoiceId = invoiceId;
        row.PaymentMethodId = row.Asset + "-EXCHANGEPAY";
        row.Attribution = AttributionKind.Matched;
        row.Reason = null;
        row.PaymentId = row.AccountKey + ":" + row.DepositId;
        row.PaymentStatus = "Settled";
    };

    [Fact]
    public async Task The_deposits_report_lists_what_the_store_s_accounts_received_between_two_times_the_oldest_first()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await using (var db = database.CreateContext())
        {
            db.Deposits.AddRange(
                // A second too early and a second too late.
                Deposit(world.Main, "too-early", From.AddSeconds(-1), 3m),
                Deposit(world.Main, "too-late", To.AddSeconds(1), 3m),
                // At the two times themselves; nobody owns the first, and its amount is less than one.
                Deposit(world.Main, "at-the-start", From, 0.5m),
                Deposit(world.Main, "at-the-end", To, 7m, PaidTo("inv-9")),
                // Credited to an invoice, on the store's other account, with decimals the database keeps to the last zero.
                Deposit(world.Second, "paid", From.AddDays(1), 12.340000m, PaidTo("inv-7")),
                // Set aside by a person; the exchange named no network of BTCPay Server's, only its own word for it.
                Deposit(world.Main, "aside", From.AddDays(2), 1000m, row =>
                {
                    row.SetAsideAt = From.AddDays(3);
                    row.State = DepositState.Failed;
                    (row.NetworkId, row.Chain, row.TxId, row.Asset) = (null, "TRC20", null, "USDC");
                }),
                // Two at the same moment come in the order of their rows.
                Deposit(world.Main, "twin-b", From.AddDays(4), 2m),
                Deposit(world.Main, "twin-a", From.AddDays(4), 1m),
                // Credited to the store's invoice on an account the store no longer has.
                Deposit("account-that-is-gone", "okx:gone", "from-gone", From.AddDays(5), 0.00000001m, PaidTo("inv-8")),
                // Not the store's: another store's invoice on the same exchange account, and another store's account.
                Deposit(world.Main, "others-invoice", From.AddDays(1), 50m, PaidTo("inv-other", Other)),
                Deposit(world.Foreign, "others-paid", From.AddDays(1), 60m, PaidTo("inv-other-2", Other)),
                Deposit(world.Foreign, "others-stray", From.AddDays(1), 70m));
            await db.SaveChangesAsync();
        }

        var report = world.Deposits;
        Assert.Equal("ExchangePay deposits", report.Name);
        Assert.True(report.IsAvailable());
        var context = await AskAsync(report);

        Assert.Equal(
        [
            "Date:datetime", "ExchangeTime:datetime", "Account:string", "Exchange:string", "Asset:string", "Network:string", "Amount:amount",
            "State:string", "InvoiceId:invoice_id", "SetAside:boolean", "DepositId:string", "TransactionId:string"
        ], Columns(context));
        var (main, second) = (world.Main.View, world.Second.View);
        SameRows(
        [
            [Time(From), Time(From.AddMinutes(-2)), "Main account", main.ExchangeName, "USDT", "tron", Money("0.5", 1), "Settled", null, "no", "at-the-start", "tx-at-the-start"],
            [Time(From.AddDays(1)), Time(From.AddDays(1).AddMinutes(-2)), "Second account", second.ExchangeName, "USDT", "tron", Money("12.34", 2), "Settled", "inv-7", "no", "paid", "tx-paid"],
            [Time(From.AddDays(2)), Time(From.AddDays(2).AddMinutes(-2)), "Main account", main.ExchangeName, "USDC", "TRC20", Money("1000", 0), "Failed", null, "yes", "aside", null],
            [Time(From.AddDays(4)), Time(From.AddDays(4).AddMinutes(-2)), "Main account", main.ExchangeName, "USDT", "tron", Money("1", 0), "Settled", null, "no", "twin-a", "tx-twin-a"],
            [Time(From.AddDays(4)), Time(From.AddDays(4).AddMinutes(-2)), "Main account", main.ExchangeName, "USDT", "tron", Money("2", 0), "Settled", null, "no", "twin-b", "tx-twin-b"],
            [Time(From.AddDays(5)), Time(From.AddDays(5).AddMinutes(-2)), StoreReport.GoneAccountText, main.ExchangeName, "USDT", "tron", Money("0.00000001", 8), "Settled", "inv-8", "no", "from-gone", "tx-from-gone"],
            [Time(To), Time(To.AddMinutes(-2)), "Main account", main.ExchangeName, "USDT", "tron", Money("7", 0), "Settled", "inv-9", "no", "at-the-end", "tx-at-the-end"]
        ], context);
        Assert.NotEqual(main.ExchangeName, second.ExchangeName);

        // The two times are taken as moments, whatever offset they are written with.
        var shifted = await AskAsync(world.Deposits, from: From.AddDays(2).ToOffset(TimeSpan.FromHours(3)), to: From.AddDays(2).ToOffset(TimeSpan.FromHours(-8)));
        Assert.Equal(["aside"], shifted.Data.Select(row => Cells(row)[10]));
        // The other store reads its own, the one on the shared exchange account among them, and none of this store's.
        var others = new World(host, world.Main, world.Second, world.Foreign, new GrantedPermissions((Other, Policies.CanModifyStoreSettings)));
        var theirs = await AskAsync(others.Deposits, Other);
        Assert.Equal(["others-invoice", "others-paid", "others-stray"], theirs.Data.Select(row => Cells(row)[10]).Order(StringComparer.Ordinal));
        Assert.Equal(["Somebody else's", "Somebody else's", StoreReport.GoneAccountText], theirs.Data.Select(row => Cells(row)[2]).Order(StringComparer.Ordinal));
        // Between two times with nothing in them the report is its columns and no row.
        var empty = await AskAsync(world.Deposits, from: To.AddDays(30), to: To.AddDays(31));
        Assert.Empty(empty.Data);
        Assert.Equal(12, empty.ViewDefinition!.Fields.Count);
    }

    // ---- The settlement runs ----------------------------------------------------------------------------

    private static SettlementRunData Run(string accountId, string accountKey, string id, SettlementRunKind kind, DateTimeOffset? ended, decimal amount,
        Action<SettlementRunData>? change = null)
    {
        var run = new SettlementRunData
        {
            Id = id, StoreId = Store, AccountId = accountId, AccountKey = accountKey, HoldKey = accountKey, Kind = kind, Asset = "USDT",
            TargetAsset = kind == SettlementRunKind.Convert ? "USDC" : null, PoolId = "pool-" + id, Amount = amount, ReservedAmount = amount,
            State = ended is null ? SettlementRunState.Running : SettlementRunState.Done, CreatedAt = (ended ?? From).AddMinutes(-3),
            UpdatedAt = ended ?? From, FinishedAt = ended
        };
        change?.Invoke(run);
        return run;
    }

    private static SettlementRunData Run(TestAccount account, string id, SettlementRunKind kind, DateTimeOffset? ended, decimal amount,
        Action<SettlementRunData>? change = null) => Run(account.Id, account.AccountKey, id, kind, ended, amount, change);

    private static SettlementStepData Step(string runId, int seq, SettlementStepKind kind, decimal? sold = null, decimal? received = null) => new()
    {
        Id = $"{runId}-step-{seq}", RunId = runId, Seq = seq, Kind = kind, ClientId = $"{runId}-client-{seq}", Asset = "USDT", Amount = sold ?? 1m,
        State = SettlementStepState.Done, Sold = sold, Received = received, RequestedAt = From, AnsweredAt = From
    };

    [Fact]
    public async Task The_runs_report_lists_the_runs_that_ended_between_two_times_with_what_each_sold_and_what_arrived()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await using (var db = database.CreateContext())
        {
            db.SettlementRuns.AddRange(
                Run(world.Main, "too-early", SettlementRunKind.Convert, From.AddSeconds(-1), 5m),
                Run(world.Main, "too-late", SettlementRunKind.Convert, To.AddSeconds(1), 5m),
                // Has not ended, though it started between the two times.
                Run(world.Main, "at-work", SettlementRunKind.Convert, null, 5m, run => run.CreatedAt = From.AddDays(1)),
                // A sale in two requests, between two transfers of the exchange's own.
                Run(world.Main, "sale", SettlementRunKind.Convert, From, 25.5m),
                // A sale that failed before anything was sold.
                Run(world.Second, "sale-failed", SettlementRunKind.Convert, From.AddDays(1), 8m, run => run.State = SettlementRunState.Failed),
                // Sent to a main account: what arrived there, and one whose arrival nobody has seen.
                Run(world.Main, "sent", SettlementRunKind.Forward, From.AddDays(2), 40m, run => (run.Asset, run.ArrivedAmount) = ("USDC", 39.5m)),
                Run("account-that-is-gone", "okx:gone", "sent-unseen", SettlementRunKind.Forward, From.AddDays(3), 41m, run => run.State = SettlementRunState.Cancelled),
                Run(world.Main, "at-the-end", SettlementRunKind.Convert, To, 2m),
                // Another store's, on an account of its own.
                Run(world.Foreign, "others", SettlementRunKind.Convert, From.AddDays(1), 900m, run => run.StoreId = Other));
            db.SettlementSteps.AddRange(
                // Only what a sale's own requests sold counts, whatever another request of the run carries.
                Step("sale", 1, SettlementStepKind.TransferToTrading, 99m, 98m),
                Step("sale", 2, SettlementStepKind.Sell, 10m, 9.9m),
                Step("sale", 3, SettlementStepKind.Sell, 15.5m, 15.35m),
                // A request that never sold has no amounts.
                Step("sale", 4, SettlementStepKind.Sell),
                Step("sale", 5, SettlementStepKind.TransferToFunding),
                Step("sent", 1, SettlementStepKind.Withdraw),
                Step("at-the-end", 1, SettlementStepKind.Sell, 2m, 1.98m),
                Step("too-early", 1, SettlementStepKind.Sell, 5m, 5m),
                Step("others", 1, SettlementStepKind.Sell, 900m, 899m));
            await db.SaveChangesAsync();
        }

        var report = world.Runs;
        Assert.Equal("ExchangePay settlement runs", report.Name);
        var context = await AskAsync(report);

        Assert.Equal(
        [
            "Ended:datetime", "Started:datetime", "Kind:string", "Account:string", "Exchange:string", "Asset:string", "Amount:amount", "Sold:amount",
            "ReceivedAsset:string", "Received:amount", "State:string", "RunId:string"
        ], Columns(context));
        var (main, second) = (world.Main.View, world.Second.View);
        SameRows(
        [
            [Time(From), Time(From.AddMinutes(-3)), "Sale", "Main account", main.ExchangeName, "USDT", Money("25.5", 1), Money("25.5", 1), "USDC", Money("25.25", 2), "Done", "sale"],
            [Time(From.AddDays(1)), Time(From.AddDays(1).AddMinutes(-3)), "Sale", "Second account", second.ExchangeName, "USDT", Money("8", 0), Money("0", 0), "USDC", Money("0", 0), "Failed", "sale-failed"],
            [Time(From.AddDays(2)), Time(From.AddDays(2).AddMinutes(-3)), "Transfer", "Main account", main.ExchangeName, "USDC", Money("40", 0), null, "USDC", Money("39.5", 1), "Done", "sent"],
            [Time(From.AddDays(3)), Time(From.AddDays(3).AddMinutes(-3)), "Transfer", StoreReport.GoneAccountText, main.ExchangeName, "USDT", Money("41", 0), null, "USDT", null, "Cancelled", "sent-unseen"],
            [Time(To), Time(To.AddMinutes(-3)), "Sale", "Main account", main.ExchangeName, "USDT", Money("2", 0), Money("2", 0), "USDC", Money("1.98", 2), "Done", "at-the-end"]
        ], context);

        var others = new World(host, world.Main, world.Second, world.Foreign, new GrantedPermissions((Other, Policies.CanModifyStoreSettings)));
        var theirs = Assert.Single((await AskAsync(others.Runs, Other)).Data);
        Assert.Equal(("others", "Somebody else's", Money("900", 0), Money("899", 0)), (Cells(theirs)[11], Cells(theirs)[3], Cells(theirs)[7], Cells(theirs)[9]));
    }

    [Fact]
    public async Task An_exchange_account_the_store_has_twice_is_named_by_the_row_s_own_account_and_else_by_the_first_in_the_store_s_order()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        // The exchange account of "Main account" under a second key: the store has it twice.
        var twin = await host.AddAccountAsync(Store, "okx", uid: world.Main.Exchange.Uid, label: "Main account, second key");
        Assert.Equal(world.Main.AccountKey, twin.AccountKey);
        await using (var db = database.CreateContext())
        {
            db.SettlementRuns.AddRange(
                // A run knows the account that made it.
                Run(twin, "of-the-second-key", SettlementRunKind.Convert, From, 5m),
                // Its account was taken away, and the exchange account is still the store's.
                Run("account-that-is-gone", twin.AccountKey, "of-a-key-that-is-gone", SettlementRunKind.Convert, From.AddDays(1), 5m));
            db.PayoutWithdrawals.AddRange(
                Withdrawal(twin, "of-the-second-key", From, 5m),
                Withdrawal("account-that-is-gone", twin.AccountKey, "of-a-key-that-is-gone", From.AddDays(1), 5m));
            // A deposit belongs to the exchange account, whichever key read it.
            db.Deposits.Add(Deposit(twin, "on-both", From, 3m));
            await db.SaveChangesAsync();
        }

        static string?[] Accounts(QueryContext context, int column) => context.Data.Select(row => Cells(row)[column]).ToArray();
        var runs = await AskAsync(world.Runs);
        var payouts = await AskAsync(world.Payouts);
        var deposits = await AskAsync(world.Deposits);

        Assert.Equal("Account:string", Columns(runs)[3]);
        Assert.Equal(["Main account, second key", "Main account"], Accounts(runs, 3));
        var column = Array.IndexOf(Columns(payouts), "Account:string");
        Assert.Equal(["Main account, second key", "Main account"], Accounts(payouts, column));
        Assert.Equal("Account:string", Columns(deposits)[2]);
        Assert.Equal(["Main account"], Accounts(deposits, 2));
    }

    // ---- The payout withdrawals --------------------------------------------------------------------------

    private static PayoutWithdrawalData Withdrawal(string accountId, string accountKey, string id, DateTimeOffset? ended, decimal amount,
        Action<PayoutWithdrawalData>? change = null)
    {
        var at = ended ?? From.AddDays(1);
        var row = new PayoutWithdrawalData
        {
            Id = id, PayoutId = "payout-" + id, StoreId = Store, AccountId = accountId, AccountKey = accountKey, HoldKey = accountKey, Asset = "USDT",
            NetworkId = "tron", Chain = "TRX", Address = Address, PayoutAmount = amount, RequestAmount = amount, ConfirmedFee = 1m,
            FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id, State = PayoutWithdrawalState.Completed, SyncedState = PayoutWithdrawals.CompletedMark,
            ExternalId = "ext-" + id, TxId = "0x" + id, Fee = 0.8m, RequestedAt = at.AddSeconds(-40), AnsweredAt = at.AddSeconds(-30), StartedBy = User,
            CreatedAt = at.AddMinutes(-1), UpdatedAt = at, FinishedAt = ended
        };
        if (ended is null)
        {
            row.State = PayoutWithdrawalState.Queued;
            row.SyncedState = PayoutWithdrawals.InProgressMark;
            (row.ExternalId, row.TxId, row.Fee, row.RequestedAt, row.AnsweredAt) = (null, null, null, null, null);
        }
        change?.Invoke(row);
        return row;
    }

    private static PayoutWithdrawalData Withdrawal(TestAccount account, string id, DateTimeOffset? ended, decimal amount,
        Action<PayoutWithdrawalData>? change = null) => Withdrawal(account.Id, account.AccountKey, id, ended, amount, change);

    [Fact]
    public async Task The_payouts_report_lists_the_withdrawals_that_ended_between_two_times_with_both_fees()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await using (var db = database.CreateContext())
        {
            db.PayoutWithdrawals.AddRange(
                Withdrawal(world.Main, "too-early", From.AddSeconds(-1), 5m),
                Withdrawal(world.Main, "too-late", To.AddSeconds(1), 5m),
                // Not ended yet.
                Withdrawal(world.Main, "queued", null, 5m),
                Withdrawal(world.Main, "paid", From, 120.75m),
                // Refused by the exchange: no transaction, and no fee from the exchange.
                Withdrawal(world.Second, "refused", From.AddDays(1), 30m, row =>
                {
                    row.State = PayoutWithdrawalState.Refused;
                    row.SyncedState = PayoutWithdrawals.AwaitingPaymentMark;
                    (row.TxId, row.Fee, row.ConfirmedFee, row.Asset, row.NetworkId) = (null, null, 2.5m, "USDC", "ethereum");
                }),
                Withdrawal("account-that-is-gone", "okx:gone", "from-gone", From.AddDays(2), 0.001m),
                Withdrawal(world.Main, "at-the-end", To, 9m),
                Withdrawal(world.Foreign, "others", From.AddDays(1), 700m, row => row.StoreId = Other));
            await db.SaveChangesAsync();
        }

        var report = world.Payouts;
        Assert.Equal("ExchangePay payout withdrawals", report.Name);
        var context = await AskAsync(report);

        Assert.Equal(
        [
            "Ended:datetime", "Started:datetime", "PayoutId:string", "Account:string", "Exchange:string", "Asset:string", "Network:string",
            "Amount:amount", "ConfirmedFee:amount", "ReportedFee:amount", "State:string", "Destination:string", "TransactionId:string"
        ], Columns(context));
        var (main, second) = (world.Main.View, world.Second.View);
        SameRows(
        [
            [Time(From), Time(From.AddMinutes(-1)), "payout-paid", "Main account", main.ExchangeName, "USDT", "tron", Money("120.75", 2), Money("1", 0), Money("0.8", 1), "Completed", Address, "0xpaid"],
            [Time(From.AddDays(1)), Time(From.AddDays(1).AddMinutes(-1)), "payout-refused", "Second account", second.ExchangeName, "USDC", "ethereum", Money("30", 0), Money("2.5", 1), null, "Refused", Address, null],
            [Time(From.AddDays(2)), Time(From.AddDays(2).AddMinutes(-1)), "payout-from-gone", StoreReport.GoneAccountText, main.ExchangeName, "USDT", "tron", Money("0.001", 3), Money("1", 0), Money("0.8", 1), "Completed", Address, "0xfrom-gone"],
            [Time(To), Time(To.AddMinutes(-1)), "payout-at-the-end", "Main account", main.ExchangeName, "USDT", "tron", Money("9", 0), Money("1", 0), Money("0.8", 1), "Completed", Address, "0xat-the-end"]
        ], context);

        var others = new World(host, world.Main, world.Second, world.Foreign, new GrantedPermissions((Other, Policies.CanManagePayouts)));
        var theirs = Assert.Single((await AskAsync(others.Payouts, Other)).Data);
        Assert.Equal(("payout-others", "Somebody else's"), (Cells(theirs)[2], Cells(theirs)[3]));
    }

    // ---- What every report holds to ------------------------------------------------------------------------

    public static TheoryData<Type, string> Reports => new()
    {
        { typeof(DepositsReport), Policies.CanModifyStoreSettings },
        { typeof(SettlementRunsReport), Policies.CanModifyStoreSettings },
        { typeof(PayoutWithdrawalsReport), Policies.CanManagePayouts }
    };

    /// <summary>One row of each kind between the two times, in the store.</summary>
    private async Task OneOfEachAsync(World world)
    {
        await using var db = database.CreateContext();
        db.Deposits.Add(Deposit(world.Main, "one", From.AddDays(1), 5m));
        db.SettlementRuns.Add(Run(world.Main, "one", SettlementRunKind.Convert, From.AddDays(1), 5m));
        db.PayoutWithdrawals.Add(Withdrawal(world.Main, "one", From.AddDays(1), 5m));
        await db.SaveChangesAsync();
    }

    private static void OnlySaysWhoItIsFor(QueryContext context, string policy)
    {
        Assert.Equal(["Notice:string"], Columns(context));
        Assert.Empty(context.ViewDefinition!.Charts);
        var line = Assert.Single(Assert.Single(context.Data));
        Assert.Equal($"This report is for those who may open the same list on the plugin's pages. It needs the permission {policy} in this store.", line);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public async Task A_report_shows_its_rows_only_to_who_may_open_the_plugin_s_page_with_the_same_rows(Type kind, string policy)
    {
        // Whoever may view BTCPay Server's reports is offered these too; the rows are for fewer people.
        Assert.NotEqual(Policies.CanViewReports, policy);
        var world = await WorldAsync();
        await using var host = world.Host;
        await OneOfEachAsync(world);

        // With the permission of the plugin's page: the row, and the one question that was asked.
        var shown = await AskAsync(world.Report(kind));
        Assert.Single(shown.Data);
        Assert.True(shown.ViewDefinition!.Fields.Count > 1);
        Assert.Equal([(Store, policy)], world.Granted.Calls);

        // With every other permission the three reports know, in this store, and with this one in another store: one line that says so.
        (string, string)[] others =
        [
            .. Reports.Select(r => (string)r.Data.Item2).Distinct().Where(p => p != policy).Select(p => (Store, p)), (Store, Policies.CanViewReports),
            (Store, Policies.CanViewStoreSettings), (Other, policy)
        ];
        var lacking = new GrantedPermissions(others);
        OnlySaysWhoItIsFor(await AskAsync(world.Report(kind, lacking.Request())), policy);
        Assert.Equal([(Store, policy)], lacking.Calls);
        // Nobody can be asked where no request is at hand, and a report about no store is nobody's.
        OnlySaysWhoItIsFor(await AskAsync(world.Report(kind, GrantedPermissions.NoRequest())), policy);
        var all = new GrantedPermissions(("", policy), (" ", policy));
        OnlySaysWhoItIsFor(await AskAsync(world.Report(kind, all.Request()), store: ""), policy);
        OnlySaysWhoItIsFor(await AskAsync(world.Report(kind, all.Request()), store: " "), policy);
        Assert.Empty(all.Calls);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public async Task Once_the_plugin_s_data_is_being_removed_a_report_is_not_offered_and_shows_no_row(Type kind, string policy)
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await OneOfEachAsync(world);
        var report = world.Report(kind);
        Assert.True(report.IsAvailable());
        Assert.Single((await AskAsync(report)).Data);
        // A report that is being read is a turn the removal waits for, and it is given back.
        Assert.Equal(0, host.Get<RemovalState>().AtWork);

        host.Get<RemovalState>().Begin();

        Assert.False(report.IsAvailable());
        var asked = world.Granted.Calls.Count;
        OnlySaysWhoItIsFor(await AskAsync(report), policy);
        // Nobody was asked, and the database is not opened: its tables may be gone already.
        Assert.Equal(asked, world.Granted.Calls.Count);
        OnlySaysWhoItIsFor(await AskAsync(world.Report(kind, db: new NoDatabase())), policy);
        Assert.Equal(asked, world.Granted.Calls.Count);
    }

    /// <summary>A database that must not be opened.</summary>
    private sealed class NoDatabase : IDbContextFactory<ExchangePayDbContext>
    {
        public const string Words = "The database was opened.";

        public ExchangePayDbContext CreateDbContext() => throw new InvalidOperationException(Words);
    }

    // ---- A report that fails ----------------------------------------------------------------------------------

    private const string FailedLine = "This report could not be read. If it covers a long time, try a shorter one. The server's log names the kind of error.";

    private static void OnlySaysItFailed(QueryContext context)
    {
        Assert.Equal(["Notice:string"], Columns(context));
        Assert.Empty(context.ViewDefinition!.Charts);
        Assert.Equal(FailedLine, Assert.Single(Assert.Single(context.Data)));
    }

    /// <summary>The one line the log has about a report that failed: it names the store, the report and the kind of error.</summary>
    private static void LoggedOnce(World world, string report, string error)
    {
        var line = Assert.Single(world.Host.Logs.Of<StoreReport>());
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal($"Store {Store}: the report \"{report}\" could not be read ({error})", line.Message);
        // The error itself is not handed to the log: its text and its stack would be written out with it.
        Assert.Null(line.Exception);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public async Task A_report_that_cannot_be_read_says_so_in_one_line_and_in_the_log_and_lets_no_exception_out(Type kind, string policy)
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await OneOfEachAsync(world);
        var report = world.Report(kind, db: new NoDatabase());

        // BTCPay Server takes an exception that leaves a page with a plugin in its stack as the plugin's crash.
        OnlySaysItFailed(await AskAsync(report));

        Assert.Equal([(Store, policy)], world.Granted.Calls);
        LoggedOnce(world, report.Name, nameof(InvalidOperationException));
        Assert.DoesNotContain(NoDatabase.Words, host.Logs.Everything, StringComparison.Ordinal);
        // The turn the report took is given back: the removal does not wait for a report that failed.
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
        // The next reader is answered as if nothing had happened.
        Assert.Single((await AskAsync(world.Report(kind))).Data);
    }

    /// <summary>A report that adds a row and then does what a test tells it to.</summary>
    private sealed class HalfRead(IDbContextFactory<ExchangePayDbContext> dbFactory, RemovalState removal, IHttpContextAccessor http,
        ILogger<StoreReport> logger) : StoreReport(dbFactory, removal, http, logger)
    {
        public const string Title = "A report of a test";

        public Func<Task> Then { get; set; } = () => Task.CompletedTask;
        public bool NoColumns { get; set; }

        public override string Name => Title;

        protected override string Policy => Policies.CanModifyStoreSettings;

        protected override ViewDefinition Definition() => NoColumns
            ? throw new NotSupportedException("no-columns-secret")
            : new ViewDefinition
            {
                Fields = [new StoreReportResponse.Field("Word", "string"), new StoreReportResponse.Field("Other", "string")],
                Charts = [new ChartDefinition { Name = "A total", Groups = ["Word"], Totals = ["Word"], Aggregates = [] }]
            };

        protected override async Task FillAsync(ExchangePayDbContext db, QueryContext context, CancellationToken cancellationToken)
        {
            var row = context.CreateData();
            row.Add("a row");
            row.Add("that was read");
            context.Data.Add(row);
            await Then();
        }
    }

    [Fact]
    public async Task A_report_that_fails_half_way_shows_none_of_its_rows()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        var report = (HalfRead)world.Report(typeof(HalfRead));

        // As long as nothing fails the row is there, with its columns and its total.
        var whole = await AskAsync(report);
        Assert.Equal(["a row", "that was read"], Assert.Single(whole.Data));
        Assert.Equal(["Word:string", "Other:string"], Columns(whole));
        Assert.Single(whole.ViewDefinition!.Charts);
        Assert.Empty(host.Logs.Of<StoreReport>());

        // Half a list reads as a whole one: after an error the row that was read is gone, and so are the columns and the total.
        report.Then = () => throw new TimeoutException("half-way-secret");
        OnlySaysItFailed(await AskAsync(report));
        LoggedOnce(world, HalfRead.Title, nameof(TimeoutException));
        Assert.DoesNotContain("half-way-secret", host.Logs.Everything, StringComparison.Ordinal);
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
    }

    [Fact]
    public async Task A_report_whose_columns_cannot_be_made_fails_like_one_whose_rows_cannot_be_read()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        var report = (HalfRead)world.Report(typeof(HalfRead));
        report.NoColumns = true;

        OnlySaysItFailed(await AskAsync(report));

        LoggedOnce(world, HalfRead.Title, nameof(NotSupportedException));
        Assert.DoesNotContain("no-columns-secret", host.Logs.Everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_whose_reader_has_left_ends_without_an_exception_and_without_a_line_in_the_log()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        var report = (HalfRead)world.Report(typeof(HalfRead));
        using var gone = new CancellationTokenSource();
        report.Then = () =>
        {
            gone.Cancel();
            gone.Token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var context = new QueryContext(Store, From, To);

        await report.Query(context, gone.Token);

        // Nobody reads the answer; it holds no half list all the same.
        OnlySaysItFailed(context);
        Assert.Empty(host.Logs.Of<StoreReport>());
        Assert.Equal(0, host.Get<RemovalState>().AtWork);

        // A read that was given up while the reader still waits is an error like any other.
        report.Then = () => throw new OperationCanceledException("given-up-secret");
        OnlySaysItFailed(await AskAsync(report));
        LoggedOnce(world, HalfRead.Title, nameof(OperationCanceledException));
        Assert.DoesNotContain("given-up-secret", host.Logs.Everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_asked_about_nothing_is_the_one_mistake_it_does_not_take()
    {
        var world = await WorldAsync();
        await using var host = world.Host;

        await Assert.ThrowsAsync<ArgumentNullException>(() => world.Report(typeof(HalfRead)).Query(null!, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public async Task Every_total_of_a_report_is_worked_out_from_columns_the_report_has(Type kind, string policy)
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        var view = (await AskAsync(world.Report(kind))).ViewDefinition!;
        Assert.NotNull(policy);

        var columns = view.Fields.ToDictionary(f => f.Name, f => f.Type, StringComparer.Ordinal);
        Assert.NotEmpty(view.Charts);
        Assert.All(view.Charts, chart =>
        {
            Assert.False(string.IsNullOrWhiteSpace(chart.Name));
            // What rows are grouped by is text; what is added up is an amount; a total is over one of the groups.
            Assert.NotEmpty(chart.Groups);
            Assert.All(chart.Groups, group => Assert.Equal("string", columns[group]));
            Assert.NotEmpty(chart.Aggregates);
            Assert.All(chart.Aggregates, sum => Assert.Equal("amount", columns[sum]));
            Assert.All(chart.Totals, total => Assert.Contains(total, chart.Groups));
            // Amounts of different assets are never added into one number.
            Assert.False(chart.HasGrandTotal);
            Assert.Contains(chart.Groups[0], new[] { "Asset", "ReceivedAsset" });
        });
        Assert.Equal(view.Charts.Count, view.Charts.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count());
        // The page tells the kinds of column it knows; a kind it does not know is shown as text nobody can add up.
        string[] known = ["datetime", "string", "amount", "invoice_id", "boolean"];
        Assert.All(view.Fields, field => Assert.Contains(field.Type, known));
    }

    // ---- How the database is asked --------------------------------------------------------------------------

    [Fact]
    public async Task The_deposits_report_reads_the_deposits_of_its_two_times_and_not_the_years_before()
    {
        var recording = new RecordingDatabase(database);
        var world = await WorldAsync();
        await using var host = world.Host;
        // A year of deposits, one every quarter of an hour: half on the store's account and paid to its invoices, the rest other stores'.
        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."Deposits" ("Id","AccountId","AccountKey","DepositId","Asset","NetworkId","Amount","State","RawStatus",
                 "IsInternal","Timestamp","FirstSeen","LastSeen","StoreId","InvoiceId","AssignedManually")
             SELECT 'history-d' || i,
                 CASE WHEN i % 2 = 0 THEN '{world.Main.Id}' ELSE 'history' || (i % 19) END,
                 CASE WHEN i % 2 = 0 THEN '{world.Main.AccountKey}' ELSE 'okx:history' || (i % 19) END,
                 'history-dep' || i, CASE WHEN i % 4 = 0 THEN 'USDC' ELSE 'USDT' END, 'tron', 10 + i % 7, 'Settled', 'ok', false, t, t, t,
                 CASE WHEN i % 2 = 0 THEN CASE WHEN i % 10 = 0 THEN NULL ELSE '{Store}' END ELSE 'history-store' || (i % 5) END,
                 CASE WHEN i % 10 = 0 THEN NULL ELSE 'history-inv' || i END, false
             FROM (SELECT i, TIMESTAMPTZ '2026-02-08 00:00:00+00' - i * interval '15 minutes' AS t FROM generate_series(1, 35040) i) history;
             ANALYZE "{S}"."Deposits";
             """);
        var report = new DepositsReport(recording, host.Get<RemovalState>(), world.Granted.Request(), host.Logs.For<StoreReport>());

        var context = await AskAsync(report, from: To.AddDays(-3), to: To.AddDays(-2));

        // Half of a day's 96, and the one at the day's first moment.
        Assert.Equal(49, context.Data.Count);
        var plan = Assert.Single(await recording.PlansAsync(), p => p.Touches("Deposits"));
        Assert.True(plan.Uses("IX_Deposits_FirstSeen"), plan.ToString());
        Assert.False(plan.ReadsAllOf("Deposits"), plan.ToString());
    }
}
