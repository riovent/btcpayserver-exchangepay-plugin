using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A main account never receives customer payments: no exchange account has both roles on one server, and
/// nothing that arrives at a main account is stored as a deposit.
/// </summary>
public sealed class MainAccountTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    [Theory]
    [InlineData(AccountRole.Receive, AccountRole.Main)]
    [InlineData(AccountRole.Main, AccountRole.Receive)]
    public async Task One_exchange_account_never_has_both_roles_on_one_server(AccountRole first, AccountRole second)
    {
        await using var host = await TestHost.CreateAsync(database);
        Assert.True((await TryAddAsync(host, "store-a", "binance", "4711", first)).Ok);

        // Another store and another API key, but the same exchange account.
        var refused = await TryAddAsync(host, "store-b", "binance", "4711", second);

        Assert.Equal([second == AccountRole.Main ? AccountService.MainAlsoReceivesText : AccountService.ReceiveAlsoMainText], refused.Errors);
        Assert.Empty(await host.Accounts.ListAsync("store-b"));
        // The same role a second time is fine, and so is another account of the exchange in the other role.
        Assert.True((await TryAddAsync(host, "store-b", "binance", "4711", first)).Ok);
        Assert.True((await TryAddAsync(host, "store-b", "binance", "4712", second)).Ok);
    }

    [Theory]
    [InlineData(null, "4711")]
    [InlineData("4711", null)]
    [InlineData(null, null)]
    public async Task Accounts_the_exchange_does_not_name_exclude_the_other_role_at_their_exchange(string? firstUid, string? secondUid)
    {
        foreach (var (first, second) in new[] { (AccountRole.Main, AccountRole.Receive), (AccountRole.Receive, AccountRole.Main) })
        {
            await using var host = await TestHost.CreateAsync(database);
            Assert.True((await TryAddAsync(host, "store-a", "bitstamp", firstUid, first)).Ok);

            var refused = await TryAddAsync(host, "store-b", "bitstamp", secondUid, second);

            var name = (await host.Accounts.ListAsync("store-a")).Single().ExchangeName;
            Assert.Equal([second == AccountRole.Main ? AccountService.MainMayAlsoReceiveText(name) : AccountService.ReceiveMayAlsoBeMainText(name)],
                refused.Errors);
            Assert.Empty(await host.Accounts.ListAsync("store-b"));
            // An account at another exchange is another account for certain.
            Assert.True((await TryAddAsync(host, "store-b", "okx", secondUid, second)).Ok);
        }
    }

    [Fact]
    public async Task A_role_is_not_changed_into_one_the_exchange_account_must_not_have()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync("store-a", uid: "4711");
        var second = await host.AddAccountAsync("store-b", uid: "4711");

        var refused = await host.Accounts.UpdateAsync("store-b", second.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.Equal([AccountService.MainAlsoReceivesText], refused.Errors);
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(second.Id)).Role);

        // Once the other row is gone the account can be a main account, and then the rule holds the other way round.
        Assert.True((await host.Accounts.DeleteAsync("store-a", first.Id)).Ok);
        Assert.True((await host.Accounts.UpdateAsync("store-b", second.Id, new AccountUpdate { Role = AccountRole.Main })).Ok);
        var back = await TryAddAsync(host, "store-a", "binance", "4711", AccountRole.Receive);
        Assert.Equal([AccountService.ReceiveAlsoMainText], back.Errors);
    }

    [Fact]
    public async Task The_role_rule_is_asked_after_a_change_of_role_that_is_under_way_and_not_beside_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var theirs = await host.AddAccountAsync("store-a", uid: "4711", role: AccountRole.Main);

        // That account is becoming a receiving account: the change holds the role lock of its exchange,
        // was let through, and is not committed yet.
        await using var underWay = await OpenTransaction.StartAsync(database, async db =>
        {
            await NamedLocks.TakeAsync(db, AccountService.RoleLock("binance"), CancellationToken.None);
            await db.Accounts.Where(a => a.Id == theirs.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Role, AccountRole.Receive));
        });

        // At that moment another store connects the same exchange account as its main account. Asked beside
        // the change, the rule would find a main account only and let it through.
        var adding = TryAddAsync(host, "store-b", "binance", "4711", AccountRole.Main);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(adding.IsCompleted);

        await underWay.CommitAsync();
        var refused = await adding;
        Assert.Equal([AccountService.MainAlsoReceivesText], refused.Errors);
        Assert.Empty(await host.Accounts.ListAsync("store-b"));
    }

    [Fact]
    public async Task A_change_of_role_waits_for_whoever_asks_the_role_rule_of_its_exchange_at_that_moment()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync("store-a", uid: "4711");
        var other = await host.AddAccountAsync("store-a", uid: "4712");

        await using var asking = await OpenTransaction.StartAsync(database,
            db => NamedLocks.TakeAsync(db, AccountService.RoleLock("binance"), CancellationToken.None));

        var changing = host.Accounts.UpdateAsync("store-a", account.Id, new AccountUpdate { Role = AccountRole.Main });
        // A change that touches no role does not wait: the rule is not asked for it.
        Assert.True((await host.Accounts.UpdateAsync("store-a", other.Id, new AccountUpdate { Label = "Renamed" })).Ok);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(changing.IsCompleted);

        await asking.CommitAsync();
        Assert.True((await changing).Ok);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(account.Id)).Role);
    }

    [Fact]
    public async Task The_role_lock_of_one_exchange_holds_up_nobody_at_another()
    {
        await using var host = await TestHost.CreateAsync(database);
        await using var asking = await OpenTransaction.StartAsync(database,
            db => NamedLocks.TakeAsync(db, AccountService.RoleLock("binance"), CancellationToken.None));

        Assert.True((await TryAddAsync(host, "store-a", "okx", "4711", AccountRole.Main)).Ok);
    }

    [Fact]
    public async Task Saving_an_account_in_the_role_it_already_has_is_not_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("store-a", uid: "4711");
        var second = await host.AddAccountAsync("store-b", uid: "4711");
        // Rows as they could have been saved before the rule existed.
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == second.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Role, AccountRole.Main));

        var result = await host.Accounts.UpdateAsync("store-b", second.Id, new AccountUpdate { Label = "Renamed", Role = AccountRole.Main });

        Assert.True(result.Ok);
        Assert.Equal("Renamed", result.Account!.Label);
    }

    [Fact]
    public async Task An_account_an_invoice_holds_does_not_become_a_main_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");

        var refused = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.Equal([AccountService.InvoiceHoldsReceivingAccountText], refused.Errors);
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(account.Id)).Role);

        await host.Reservations.ReleaseAsync(reservation.Id);
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main })).Ok);
    }

    [Fact]
    public async Task Nothing_that_arrives_at_a_main_account_is_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, role: AccountRole.Main);
        var receiving = await host.AddAccountAsync(Store, "okx");

        var ignored = await host.Deposits.ProcessAsync(await host.AccountRowAsync(main.Id), ["USDT"],
            [host.Deposit("at-main", 25m)], host.Now);

        Assert.Equal(ProcessSummary.Empty, ignored);
        Assert.Empty(await host.AllDepositsAsync());

        // The same read through a receiving account is stored as always.
        await host.Deposits.ProcessAsync(await host.AccountRowAsync(receiving.Id), ["USDT"],
            [host.Deposit("at-receiving", 25m)], host.Now);
        Assert.Equal("at-receiving", Assert.Single(await host.AllDepositsAsync()).DepositId);
    }

    [Fact]
    public async Task The_assets_and_networks_of_a_main_account_are_read_again_when_they_got_old()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        // A transfer to a main account is planned from what its exchange offers now.
        var main = await host.AddAccountAsync(Store, role: AccountRole.Main);
        var disabled = await host.AddAccountAsync(Store, "okx", role: AccountRole.Main, enabled: false);
        host.Advance(CatalogueRefresher.MaxAge);
        main.Exchange.Offer("USDC", "tron", "TRX");

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        var read = await host.Accounts.GetAsync(Store, main.Id);
        Assert.Equal(host.Now, read!.CatalogueAt);
        Assert.Contains(read.Catalogue, n => n.Asset == "USDC");
        // A main account that is switched off is left alone like any other.
        var left = await host.Accounts.GetAsync(Store, disabled.Id);
        Assert.NotEqual(host.Now, left!.CatalogueAt);
    }

    /// <summary>Tries to connect an account with a key of its own. A null id is an exchange that names no account.</summary>
    private static Task<AccountResult> TryAddAsync(TestHost host, string store, string exchange, string? uid, AccountRole role)
    {
        var apiKey = "role-key-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(apiKey, new FakeExchange { Uid = uid }.Offer("USDT", "tron", "TRX"));
        return host.Accounts.AddAsync(store, new AccountInput
        {
            Exchange = exchange,
            Role = role,
            ApiKey = apiKey,
            ApiSecret = "secret-secret",
            Passphrase = "phrase-phrase"
        });
    }
}
