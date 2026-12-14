using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What protects a request that moves money from a change to the account it was sent from: the date of a
/// key the exchange cannot show to belong to the same account, and the accounts that cannot be deleted yet.
/// </summary>
public sealed class AccountUnderOpenRequestTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    [Fact]
    public async Task A_new_key_the_exchange_shows_to_be_of_the_same_account_is_not_dated()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "same");
        host.Exchanges.Register("rotated-key-0001", new FakeExchange { Uid = "same" }.Offer("USDT", "tron", "TRX"));

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-key-0001", ApiSecret = "new-secret" });

        Assert.True(result.Ok);
        Assert.Null((await host.AccountRowAsync(account.Id)).KeyChangedAt);
    }

    [Fact]
    public async Task A_new_key_is_dated_when_the_exchange_names_no_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountWithoutIdAsync(Store);
        host.Exchanges.Register("rotated-anon-0001", new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));
        var before = DateTimeOffset.UtcNow;

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-anon-0001", ApiSecret = "new-secret" });

        Assert.True(result.Ok);
        var row = await host.AccountRowAsync(account.Id);
        // The stored account key stays: the merchant says it is the same account.
        Assert.Equal(account.AccountKey, row.AccountKey);
        // The date is the database's, not that of the server's clock, which these tests hold still.
        Assert.NotNull(row.KeyChangedAt);
        Assert.InRange(row.KeyChangedAt.Value, before.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        // Nothing is at stake on the account, so nothing is paused.
        await using var db = database.CreateContext();
        Assert.Equal(0, await db.SettlementPauses.CountAsync());
    }

    [Fact]
    public async Task A_new_key_that_no_longer_reports_the_account_id_is_dated()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "known");
        host.Exchanges.Register("rotated-key-0002", new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-key-0002", ApiSecret = "new-secret" });

        Assert.True(result.Ok);
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(account.AccountKey, row.AccountKey);
        Assert.NotNull(row.KeyChangedAt);
    }

    [Fact]
    public async Task Entering_the_stored_key_again_is_not_a_change()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountWithoutIdAsync(Store);
        Assert.True(host.Secrets.TryUnprotectCredentials((await host.AccountRowAsync(account.Id)).Credentials, out var stored));

        var result = await host.Accounts.UpdateAsync(Store, account.Id,
            new AccountUpdate { ApiKey = stored.ApiKey, ApiSecret = stored.ApiSecret, Passphrase = stored.Passphrase });

        Assert.True(result.Ok);
        Assert.Null((await host.AccountRowAsync(account.Id)).KeyChangedAt);
    }

    [Fact]
    public async Task A_changed_region_is_dated_like_a_new_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var known = await host.AddAccountAsync(Store, uid: "known");
        var anonymous = await host.AddAccountWithoutIdAsync(Store);
        await using (var db = database.CreateContext())
            await db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Region, "elsewhere"));

        Assert.True((await host.Accounts.UpdateAsync(Store, known.Id, new AccountUpdate { Region = "" })).Ok);
        Assert.True((await host.Accounts.UpdateAsync(Store, anonymous.Id, new AccountUpdate { Region = "" })).Ok);

        // The exchange named the same account on the other site, so that one is known to be the same.
        Assert.Null((await host.AccountRowAsync(known.Id)).KeyChangedAt);
        var row = await host.AccountRowAsync(anonymous.Id);
        Assert.Null(row.Region);
        Assert.NotNull(row.KeyChangedAt);
    }

    [Fact]
    public async Task A_dated_key_change_pauses_the_account_once_while_a_pool_holds_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountWithoutIdAsync(Store);
        // The pool of another store on the same exchange account: the pause is for the exchange account.
        await SaveAsync(new SettlementPoolData
        {
            Id = "pool-1", StoreId = "store-b", AccountKey = account.AccountKey, Asset = "USDT", Available = 5m, UpdatedAt = TestHost.Start
        });
        host.Exchanges.Register("rotated-anon-0002", new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));
        host.Exchanges.Register("rotated-anon-0003", new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));

        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-anon-0002", ApiSecret = "secret-2" })).Ok);
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-anon-0003", ApiSecret = "secret-3" })).Ok);

        await using var db = database.CreateContext();
        var pause = Assert.Single(await db.SettlementPauses.ToListAsync());
        Assert.Equal($"account:{account.AccountKey}", pause.Scope);
        Assert.Equal(SettlementPauseReason.KeyChanged, pause.Reason);
        Assert.Null(pause.CreatedBy);
        Assert.Null(pause.LiftedAt);
    }

    [Fact]
    public async Task A_dated_key_change_pauses_the_account_while_a_request_is_open()
    {
        await using var host = await TestHost.CreateAsync(database);
        var selling = await host.AddAccountWithoutIdAsync(Store);
        var paying = await host.AddAccountWithoutIdAsync(Store, "okx");
        var idle = await host.AddAccountWithoutIdAsync(Store, "kucoin");
        await SaveAsync(Run(selling, "run-1"), Payout(paying, "payout-1"),
            Run(idle, "run-2", r => { r.State = SettlementRunState.Done; r.FinishedAt = TestHost.Start; }));
        foreach (var (account, key) in new[] { (selling, "rotated-anon-0004"), (paying, "rotated-anon-0005"), (idle, "rotated-anon-0006") })
        {
            host.Exchanges.Register(key, new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));
            var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = key, ApiSecret = "secret", Passphrase = "phrase" });
            Assert.True(result.Ok, string.Join(" ", result.Errors));
        }

        await using var db = database.CreateContext();
        var scopes = await db.SettlementPauses.Select(p => p.Scope).OrderBy(s => s).ToListAsync();
        Assert.Equal(new[] { $"account:{selling.AccountKey}", $"account:{paying.AccountKey}" }.Order(), scopes);
    }

    [Fact]
    public async Task An_account_with_a_run_that_has_not_ended_cannot_be_deleted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SaveAsync(Run(account, "run-1"));

        var refused = await host.Accounts.DeleteAsync(Store, account.Id);

        Assert.Equal([AccountService.RequestNotEndedText], refused.Errors);
        Assert.NotNull(await host.Accounts.GetAsync(Store, account.Id));

        await using (var db = database.CreateContext())
            await db.SettlementRuns.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, SettlementRunState.Done)
                .SetProperty(r => r.FinishedAt, TestHost.Start));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        Assert.Null(await host.Accounts.GetAsync(Store, account.Id));
    }

    [Fact]
    public async Task An_account_with_a_payout_withdrawal_that_has_not_ended_cannot_be_deleted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var other = await host.AddAccountAsync(Store, "okx");
        await SaveAsync(Payout(account, "payout-1"));

        var refused = await host.Accounts.DeleteAsync(Store, account.Id);

        Assert.Equal([AccountService.RequestNotEndedText], refused.Errors);
        // The request of one account does not keep another.
        Assert.True((await host.Accounts.DeleteAsync(Store, other.Id)).Ok);

        await using (var db = database.CreateContext())
            await db.PayoutWithdrawals.ExecuteUpdateAsync(s => s
                .SetProperty(w => w.State, PayoutWithdrawalState.Completed)
                .SetProperty(w => w.FinishedAt, TestHost.Start));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
    }

    [Theory]
    [InlineData(ArrivalState.Waiting)]
    [InlineData(ArrivalState.Overdue)]
    public async Task A_main_account_cannot_be_deleted_while_a_transfer_to_it_is_looked_for(ArrivalState arrival)
    {
        await using var host = await TestHost.CreateAsync(database);
        var source = await host.AddAccountAsync(Store, uid: "source");
        var main = await host.AddAccountAsync(Store, "okx", uid: "main", role: AccountRole.Main);
        await SaveAsync(Destination(main, "dest-1"), Run(source, "run-1", r =>
        {
            r.Kind = SettlementRunKind.Forward;
            r.DestinationId = "dest-1";
            // The run itself is over: the withdrawal was accepted. Only the arrival is still open.
            r.State = SettlementRunState.Done;
            r.FinishedAt = TestHost.Start;
            r.ArrivalState = arrival;
        }));

        var refused = await host.Accounts.DeleteAsync(Store, main.Id);

        Assert.Equal([AccountService.TransferNotArrivedText], refused.Errors);

        await using (var db = database.CreateContext())
            await db.SettlementRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.ArrivalState, ArrivalState.Arrived));
        Assert.True((await host.Accounts.DeleteAsync(Store, main.Id)).Ok);
    }

    [Fact]
    public async Task A_main_account_cannot_be_deleted_while_a_run_towards_it_is_open()
    {
        await using var host = await TestHost.CreateAsync(database);
        var source = await host.AddAccountAsync(Store, uid: "source");
        var main = await host.AddAccountAsync(Store, "okx", uid: "main", role: AccountRole.Main);
        await SaveAsync(Destination(main, "dest-1"), Run(source, "run-1", r =>
        {
            r.Kind = SettlementRunKind.Forward;
            r.DestinationId = "dest-1";
            r.State = SettlementRunState.Ready;
        }));

        var refused = await host.Accounts.DeleteAsync(Store, main.Id);

        Assert.Equal([AccountService.TransferNotArrivedText], refused.Errors);
    }

    [Fact]
    public async Task An_account_stays_while_a_request_that_was_not_sent_can_still_turn_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // These dates are compared with the database's clock, not with the clock the tests hold still.
        var later = DateTimeOffset.UtcNow.AddHours(1);
        var earlier = DateTimeOffset.UtcNow.AddHours(-1);
        await SaveAsync(
            Run(account, "run-1", r => { r.State = SettlementRunState.Failed; r.FinishedAt = TestHost.Start; }),
            new SettlementStepData
            {
                Id = "step-1", RunId = "run-1", Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = "client-step-1", Asset = "USDT",
                Amount = 10m, State = SettlementStepState.NotSent, LookupUntil = later, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
            });

        var refused = await host.Accounts.DeleteAsync(Store, account.Id);
        Assert.Equal([AccountService.RequestStillLookedForText], refused.Errors);

        // The step's time is over, but a payout of the account is in the same place.
        await using (var db = database.CreateContext())
            await db.SettlementSteps.ExecuteUpdateAsync(s => s.SetProperty(x => x.LookupUntil, earlier));
        await SaveAsync(Payout(account, "payout-1", w =>
        {
            w.State = PayoutWithdrawalState.NotSent;
            w.FinishedAt = TestHost.Start;
            w.LookupUntil = later;
        }));
        refused = await host.Accounts.DeleteAsync(Store, account.Id);
        Assert.Equal([AccountService.RequestStillLookedForText], refused.Errors);

        await using (var db = database.CreateContext())
            await db.PayoutWithdrawals.ExecuteUpdateAsync(s => s.SetProperty(w => w.LookupUntil, earlier));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
    }

    [Fact]
    public async Task A_main_account_keeps_its_role_while_a_transfer_to_it_is_looked_for()
    {
        await using var host = await TestHost.CreateAsync(database);
        var source = await host.AddAccountAsync(Store, uid: "source");
        var main = await host.AddAccountAsync(Store, "okx", uid: "main", role: AccountRole.Main);
        await SaveAsync(Destination(main, "dest-1"), Run(source, "run-1", r =>
        {
            r.Kind = SettlementRunKind.Forward;
            r.DestinationId = "dest-1";
            r.State = SettlementRunState.Done;
            r.FinishedAt = TestHost.Start;
            r.ArrivalState = ArrivalState.Waiting;
        }));

        var refused = await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { Role = AccountRole.Receive });

        Assert.Equal([AccountService.TransferToMainOpenText], refused.Errors);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(main.Id)).Role);

        await using (var db = database.CreateContext())
            await db.SettlementRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.ArrivalState, ArrivalState.Arrived));
        Assert.True((await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { Role = AccountRole.Receive })).Ok);
    }

    // ---- Rows as later steps of settlement write them ---------------------------------------------

    private async Task SaveAsync(params object[] rows)
    {
        await using var db = database.CreateContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static string HoldKey(TestAccount account) =>
        AccountService.HoldKey(account.View.Exchange, account.View.AccountUid, account.AccountKey);

    private static SettlementRunData Run(TestAccount account, string id, Action<SettlementRunData>? change = null)
    {
        var run = new SettlementRunData
        {
            Id = id, StoreId = account.View.StoreId, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = HoldKey(account),
            Kind = SettlementRunKind.Convert, Asset = "USDT", PoolId = "pool-of-" + id, Amount = 10m, ReservedAmount = 10m,
            State = SettlementRunState.Running, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
        };
        change?.Invoke(run);
        return run;
    }

    private static PayoutWithdrawalData Payout(TestAccount account, string id, Action<PayoutWithdrawalData>? change = null)
    {
        var row = new PayoutWithdrawalData
        {
            Id = id, PayoutId = "btcpay-" + id, StoreId = account.View.StoreId, AccountId = account.Id, AccountKey = account.AccountKey,
            HoldKey = HoldKey(account), Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = "T-payee", PayoutAmount = 10m,
            RequestAmount = 10m, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id,
            State = PayoutWithdrawalState.Accepted, StartedBy = "user-1", CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
        };
        change?.Invoke(row);
        return row;
    }

    private static SettlementDestinationData Destination(TestAccount main, string id) => new()
    {
        Id = id, StoreId = main.View.StoreId, MainAccountId = main.Id, MainAccountKey = main.AccountKey, Asset = "USDT",
        NetworkId = "tron", Chain = "TRX", Address = "T-main", ReadAt = TestHost.Start
    };
}
