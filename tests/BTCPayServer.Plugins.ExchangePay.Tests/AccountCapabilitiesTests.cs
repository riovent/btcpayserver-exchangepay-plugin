using System.Net.Http;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the exchange lets an account and its key do is stored with the account at every key test and once
/// a day, and the key check by use reads the stored report.
/// </summary>
public sealed class AccountCapabilitiesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    private static readonly KeyPermissionReport ReadOnly = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };

    [Fact]
    public async Task Connecting_an_account_stores_what_the_exchange_lets_it_do()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.SupportsTrading = true;
            fake.HasSeparateTradingWallet = true;
            fake.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = false, IpRestricted = true, Notes = ["a note of the exchange"] };
        });

        var row = await host.AccountRowAsync(account.Id);
        var stored = AccountCapabilities.Parse(row.Capabilities);

        Assert.NotNull(stored);
        Assert.True(stored.SupportsTrading);
        Assert.False(stored.SupportsWithdrawal);
        Assert.True(stored.HasSeparateTradingWallet);
        Assert.True(stored.KeyReport.CanRead);
        Assert.True(stored.KeyReport.CanTrade);
        Assert.False(stored.KeyReport.CanWithdraw);
        Assert.True(stored.KeyReport.IpRestricted);
        Assert.Equal(["a note of the exchange"], stored.KeyReport.Notes);
        Assert.Equal(host.Now, row.CapabilitiesAt);
    }

    [Fact]
    public async Task A_right_the_exchange_does_not_report_is_stored_as_unknown()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.Permissions = new() { CanRead = true };
        });

        var stored = AccountCapabilities.Parse((await host.AccountRowAsync(account.Id)).Capabilities);

        Assert.NotNull(stored);
        Assert.True(stored.KeyReport.CanRead);
        Assert.Null(stored.KeyReport.CanTrade);
        Assert.Null(stored.KeyReport.CanWithdraw);
        Assert.Null(stored.KeyReport.IpRestricted);
    }

    [Fact]
    public async Task Testing_the_saved_key_stores_what_the_exchange_says_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // The key got the right to withdraw from anywhere: the test fails, and the report is true all the same.
        account.Exchange.Permissions = new() { CanRead = true, CanWithdraw = true, IpRestricted = false };
        account.Exchange.SupportsWithdrawal = true;
        host.Advance(TimeSpan.FromHours(1));

        var result = await host.Accounts.TestStoredKeyAsync(Store, account.Id);

        Assert.False(result.Ok);
        var row = await host.AccountRowAsync(account.Id);
        var stored = AccountCapabilities.Parse(row.Capabilities);
        Assert.NotNull(stored);
        Assert.True(stored.SupportsWithdrawal);
        Assert.True(stored.KeyReport.CanWithdraw);
        Assert.False(stored.KeyReport.IpRestricted);
        Assert.Equal(host.Now, row.CapabilitiesAt);
    }

    [Fact]
    public async Task A_key_test_the_exchange_does_not_answer_leaves_what_is_stored()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var before = await host.AccountRowAsync(account.Id);
        account.Exchange.AccountError = new HttpRequestException("down");
        host.Advance(TimeSpan.FromHours(1));

        var result = await host.Accounts.TestStoredKeyAsync(Store, account.Id);

        Assert.False(result.Ok);
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(before.CapabilitiesAt, row.CapabilitiesAt);
        Assert.NotNull(AccountCapabilities.Parse(row.Capabilities));
    }

    [Fact]
    public async Task A_new_key_brings_its_own_report_and_a_refused_key_none()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "same");
        host.Exchanges.Register("refused-key-0001", new FakeExchange
        {
            Uid = "same", Permissions = new() { CanRead = true, CanWithdraw = true, IpRestricted = false }
        });
        host.Exchanges.Register("rotated-key-0001", new FakeExchange
        {
            Uid = "same", SupportsTrading = true, Permissions = new() { CanRead = true, CanTrade = true, IpRestricted = true }
        }.Offer("USDT", "tron", "TRX"));
        host.Advance(TimeSpan.FromHours(1));

        var refused = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "refused-key-0001", ApiSecret = "secret" });

        Assert.False(refused.Ok);
        var kept = await host.AccountRowAsync(account.Id);
        Assert.NotEqual(host.Now, kept.CapabilitiesAt);
        // What is stored still describes the key that is saved, which cannot withdraw.
        Assert.False(AccountCapabilities.Parse(kept.Capabilities)!.KeyReport.CanWithdraw);

        var saved = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-key-0001", ApiSecret = "secret" });

        Assert.True(saved.Ok);
        var row = await host.AccountRowAsync(account.Id);
        var stored = AccountCapabilities.Parse(row.Capabilities);
        Assert.NotNull(stored);
        Assert.True(stored.SupportsTrading);
        Assert.True(stored.KeyReport.CanTrade);
        Assert.Equal(host.Now, row.CapabilitiesAt);
    }

    [Fact]
    public async Task What_a_key_may_do_is_read_again_once_a_day()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store);
        var main = await host.AddAccountAsync(Store, "okx", role: AccountRole.Main);
        account.Exchange.Permissions = new() { CanRead = true, CanTrade = true, IpRestricted = true };
        var calls = account.Exchange.AccountCalls;

        host.Advance(CatalogueRefresher.CapabilitiesMaxAge - TimeSpan.FromMinutes(1));
        await host.Refresher.RunOnceAsync();
        // Not a day yet: only the assets and networks were read.
        Assert.Equal(calls, account.Exchange.AccountCalls);

        host.Advance(TimeSpan.FromMinutes(1));
        await host.Refresher.RunOnceAsync();

        Assert.Equal(calls + 1, account.Exchange.AccountCalls);
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(host.Now, row.CapabilitiesAt);
        Assert.True(AccountCapabilities.Parse(row.Capabilities)!.KeyReport.CanTrade);
        // A main account's key is looked at like any other.
        Assert.Equal(host.Now, (await host.AccountRowAsync(main.Id)).CapabilitiesAt);

        await host.Refresher.RunOnceAsync();
        Assert.Equal(calls + 1, account.Exchange.AccountCalls);
    }

    [Fact]
    public async Task A_daily_read_that_fails_keeps_the_last_answer_and_is_tried_again_later()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store);
        var before = await host.AccountRowAsync(account.Id);
        account.Exchange.AccountError = new HttpRequestException("down");
        host.Advance(CatalogueRefresher.CapabilitiesMaxAge);

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(before.CapabilitiesAt, row.CapabilitiesAt);
        Assert.NotNull(AccountCapabilities.Parse(row.Capabilities));
        Assert.Null(row.LastError);
        // The assets and networks were read all the same, and their next read is not held back.
        Assert.Equal(host.Now, row.CatalogueAt);
        Assert.Null(host.Refresher.NotBefore(account.Id));
        Assert.Equal(host.Now + CatalogueRefresher.FirstRetry, host.Refresher.CapabilitiesNotBefore(account.Id));

        // A second failure doubles the wait, for this read only.
        host.Advance(CatalogueRefresher.FirstRetry);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(host.Now + CatalogueRefresher.FirstRetry * 2, host.Refresher.CapabilitiesNotBefore(account.Id));
        var calls = account.Exchange.AccountCalls;
        host.Advance(CatalogueRefresher.MaxAge);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(calls, account.Exchange.AccountCalls);

        account.Exchange.AccountError = null;
        host.Advance(CatalogueRefresher.FirstRetry);
        await host.Refresher.RunOnceAsync();

        Assert.Equal(host.Now, (await host.AccountRowAsync(account.Id)).CapabilitiesAt);
        Assert.Null(host.Refresher.CapabilitiesNotBefore(account.Id));
    }

    [Fact]
    public async Task An_account_from_before_anything_was_stored_is_asked_in_the_first_pass()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store);
        await using (var db = database.CreateContext())
            await db.Accounts.ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Capabilities, (string?)null)
                .SetProperty(a => a.CapabilitiesAt, (DateTimeOffset?)null));

        // Its assets and networks are fresh, so that read is not repeated.
        Assert.Equal(0, await host.Refresher.RunOnceAsync());

        var row = await host.AccountRowAsync(account.Id);
        Assert.NotNull(AccountCapabilities.Parse(row.Capabilities));
        Assert.Equal(host.Now, row.CapabilitiesAt);
    }

    [Fact]
    public void The_use_of_a_key_follows_from_what_the_account_may_do()
    {
        Assert.Equal(KeyUse.Receive, AccountService.KeyUseOf(new AccountData()));
        Assert.Equal(KeyUse.Trade, AccountService.KeyUseOf(new AccountData { MayTrade = true }));
        Assert.Equal(KeyUse.Withdraw, AccountService.KeyUseOf(new AccountData { MayWithdraw = true }));
        Assert.Equal(KeyUse.Trade | KeyUse.Withdraw, AccountService.KeyUseOf(new AccountData { MayTrade = true, MayWithdraw = true }));
        // A main account is only ever read, whatever its switches say.
        Assert.Equal(KeyUse.Receive, AccountService.KeyUseOf(new AccountData { Role = AccountRole.Main, MayTrade = true, MayWithdraw = true }));
    }

    [Fact]
    public async Task The_key_check_applies_the_policy_for_the_accounts_use_to_the_stored_report()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.Permissions = ReadOnly;
        });
        var row = await host.AccountRowAsync(account.Id);
        // The exchange is not asked again: the check reads what is stored.
        account.Exchange.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = true, IpRestricted = true };
        var calls = account.Exchange.AccountCalls;

        Assert.True(AccountService.CheckStoredKey(row).Ok);

        row.MayTrade = true;
        var trade = AccountService.CheckStoredKey(row);
        Assert.False(trade.Ok);
        Assert.Equal(KeyPolicy.Check(ReadOnly, KeyUse.Trade).Errors, trade.Errors);

        row.MayWithdraw = true;
        var both = AccountService.CheckStoredKey(row);
        Assert.Equal(KeyPolicy.Check(ReadOnly, KeyUse.Trade | KeyUse.Withdraw).Errors, both.Errors);
        Assert.Equal(2, both.Errors.Count);

        row.Role = AccountRole.Main;
        Assert.True(AccountService.CheckStoredKey(row).Ok);
        Assert.Equal(calls, account.Exchange.AccountCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"supportsTrading\":true}")]
    [InlineData("{\"supportsTrading\":true,\"keyReport\":null}")]
    public void An_account_without_a_stored_report_does_not_pass_the_key_check(string? stored)
    {
        var check = AccountService.CheckStoredKey(new AccountData { Capabilities = stored, MayTrade = true });

        Assert.False(check.Ok);
        Assert.Equal([AccountService.KeyNotReadText], check.Errors);
    }
}
