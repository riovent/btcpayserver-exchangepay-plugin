using System.Net;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges.Kraken;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// How the stored assets and networks of an account are read: which assets an exchange is asked about, who
/// a read belongs to, what a failure leaves on the account, and the refresh the server makes by itself.
/// </summary>
public sealed class CatalogueTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-catalogue";
    private const string Gone = "store-that-was-deleted";

    private static StoreData PutStore(TestHost host, params string[] assetsWithSettings)
    {
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        foreach (var asset in assetsWithSettings)
            StoreAssets.SetAccepted(store, asset, true);
        return host.Stores.Put(store);
    }

    private static string[] Assets(AccountView account) =>
        account.Catalogue.Select(n => n.Asset).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static async Task<AccountView> ViewAsync(TestHost host, string accountId) =>
        (await host.Accounts.GetAsync(Store, accountId))!;

    /// <summary>Waits for something a read that nobody awaits will do.</summary>
    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await done())
                return;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Assert.Fail("The read that was left running did not finish.");
    }

    // ---- Which assets an exchange is asked about -----------------------------------------------

    [Fact]
    public async Task An_exchange_that_is_asked_one_asset_at_a_time_is_asked_about_its_usual_assets_and_the_store_s_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host, "ADA");

        var account = await host.AddAccountAsync(Store, "kraken",
            configure: e => e.Offer("USDT", "tron").Offer("ADA", "cardano").Offer("DOT", "polkadot"));

        var asked = Assert.Single(account.Exchange.CatalogueReads);
        Assert.NotNull(asked);
        Assert.Equal(KrakenClient.DefaultCatalogueAssets.Append("ADA").Order(StringComparer.Ordinal), asked.Order(StringComparer.Ordinal));
        // DOT is offered too, but nobody asked about it.
        Assert.Equal(["ADA", "USDT"], Assets(await ViewAsync(host, account.Id)));
    }

    [Fact]
    public async Task An_exchange_that_lists_everything_at_once_is_given_no_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host, "ADA");

        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));

        Assert.Null(Assert.Single(account.Exchange.CatalogueReads));
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));
        Assert.False(CatalogueReader.DescribesAssetsOneByOne("binance"));
        Assert.True(CatalogueReader.DescribesAssetsOneByOne("kraken"));
        Assert.False(CatalogueReader.DescribesAssetsOneByOne("no-such-exchange"));
    }

    [Fact]
    public async Task Asking_about_one_asset_adds_it_and_leaves_the_rest_and_the_age_of_the_list_alone()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "kraken",
            configure: e => e.Offer("USDT", "tron").Offer("USDT", "ethereum").Offer("DOT", "polkadot"));
        var readAt = host.Now;
        host.Advance(TimeSpan.FromMinutes(10));
        // What the exchange changed meanwhile about other assets is not what was asked.
        account.Exchange.Offer("BTC", "bitcoin");

        Assert.Null(await host.Accounts.AskAboutAssetAsync(Store, account.Id, "dot"));

        Assert.Equal(["DOT"], account.Exchange.CatalogueReads[^1]);
        var view = await ViewAsync(host, account.Id);
        Assert.Equal(["DOT", "USDT"], Assets(view));
        Assert.Equal(2, view.Catalogue.Count(n => n.Asset == "USDT"));
        Assert.Equal(readAt, view.CatalogueAt);

        // An asset the account does not take is an answer too, not an error.
        Assert.Null(await host.Accounts.AskAboutAssetAsync(Store, account.Id, "ADA"));
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));

        // An answer that changed replaces the old one of that asset.
        account.Exchange.ClearNetworks().Offer("DOT", "ethereum");
        Assert.Null(await host.Accounts.AskAboutAssetAsync(Store, account.Id, "DOT"));
        view = await ViewAsync(host, account.Id);
        Assert.Equal("ethereum", Assert.Single(view.Catalogue, n => n.Asset == "DOT").NetworkId);
        Assert.Equal(2, view.Catalogue.Count(n => n.Asset == "USDT"));
    }

    [Fact]
    public async Task Asking_about_an_asset_is_refused_for_what_it_cannot_be_about()
    {
        await using var host = await TestHost.CreateAsync(database);
        var kraken = await host.AddAccountAsync(Store, "kraken");
        var binance = await host.AddAccountAsync(Store);
        var krakenCalls = kraken.Exchange.NetworkCalls;
        var binanceCalls = binance.Exchange.NetworkCalls;

        Assert.Equal("The account was not found.", await host.Accounts.AskAboutAssetAsync("other-store", kraken.Id, "DOT"));
        Assert.Equal("The asset is not known to this server.", await host.Accounts.AskAboutAssetAsync(Store, kraken.Id, "NOSUCHCOIN"));
        // The list of this account holds every asset already.
        Assert.Null(await host.Accounts.AskAboutAssetAsync(Store, binance.Id, "DOT"));

        Assert.Equal(krakenCalls, kraken.Exchange.NetworkCalls);
        Assert.Equal(binanceCalls, binance.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task A_full_read_keeps_an_asked_asset_only_when_the_store_has_settings_for_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = PutStore(host);
        var account = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        await host.Accounts.AskAboutAssetAsync(Store, account.Id, "DOT");
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));

        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(["USDT"], Assets(await ViewAsync(host, account.Id)));

        StoreAssets.SetAccepted(store, "DOT", true);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));

        // An asset that is merely switched off keeps its settings, so it is still asked about.
        StoreAssets.SetAccepted(store, "DOT", false);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));
    }

    // ---- Who a read belongs to -----------------------------------------------------------------

    [Fact]
    public async Task Whoever_asks_while_a_read_runs_waits_for_that_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var callsBefore = account.Exchange.NetworkCalls;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeNetworks = token => release.Task.WaitAsync(token);
        var waiting = 0;
        host.CatalogueReader.Awaited += _ => Interlocked.Increment(ref waiting);

        var first = host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        await UntilAsync(() => Task.FromResult(account.Exchange.NetworkCalls > callsBefore));
        var second = host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        var third = host.CatalogueReader.ReadInBackgroundAsync(account.Id);
        // A person's ask looks the account up before it reaches the read. The read is let go only when
        // all three wait for it: an ask that came after the read was over would rightly get a new one.
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref waiting) == 3));
        account.Exchange.Offer("BTC", "bitcoin");
        release.SetResult();

        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Null(await third);
        Assert.Equal(callsBefore + 1, account.Exchange.NetworkCalls);
        Assert.Contains("BTC", Assets(await ViewAsync(host, account.Id)));

        // The read is over: the next one who asks gets a new one.
        account.Exchange.BeforeNetworks = null;
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(callsBefore + 2, account.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task A_caller_that_stops_waiting_does_not_stop_the_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeNetworks = token => release.Task.WaitAsync(token);
        host.Advance(TimeSpan.FromMinutes(3));
        var waiting = 0;
        host.CatalogueReader.Awaited += _ => Interlocked.Increment(ref waiting);

        // The caller gives up once it waits for the read, and not while it still looks the account up:
        // a read that was never started would have nothing to go on with.
        using var impatient = new CancellationTokenSource();
        var asked = host.Accounts.RefreshCatalogueAsync(Store, account.Id, impatient.Token);
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref waiting) == 1));
        impatient.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        Assert.Equal(TestHost.Start, (await ViewAsync(host, account.Id)).CatalogueAt);

        account.Exchange.Offer("BTC", "bitcoin");
        release.SetResult();

        await UntilAsync(async () => (await ViewAsync(host, account.Id)).CatalogueAt == host.Now);
        var view = await ViewAsync(host, account.Id);
        Assert.Contains("BTC", Assets(view));
        Assert.Null(view.LastError);
    }

    [Fact]
    public async Task An_asset_asked_about_during_a_full_read_is_not_lost_to_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        var callsBefore = account.Exchange.NetworkCalls;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeNetworks = token => release.Task.WaitAsync(token);

        var waiting = 0;
        host.CatalogueReader.Awaited += _ => Interlocked.Increment(ref waiting);

        var full = host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        await UntilAsync(() => Task.FromResult(account.Exchange.NetworkCalls > callsBefore));
        var one = host.Accounts.AskAboutAssetAsync(Store, account.Id, "DOT");
        // The question is on its way while the full read still runs, and not after it.
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref waiting) == 2));
        release.SetResult();

        Assert.Null(await full);
        Assert.Null(await one);
        // The full read stored first and did not ask about DOT; the single question was added after it.
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));
        Assert.Equal(["DOT"], account.Exchange.CatalogueReads[^1]);
    }

    // ---- What a failure leaves on the account ---------------------------------------------------

    [Fact]
    public async Task A_read_that_works_takes_its_own_earlier_error_away_and_no_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.NetworksError = new HttpRequestException("connection refused");

        Assert.Equal("The exchange could not be reached.", await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var view = await ViewAsync(host, account.Id);
        Assert.Equal(CatalogueReader.ErrorPrefix + "The exchange could not be reached.", view.LastError);
        Assert.Equal(host.Now, view.LastErrorAt);
        Assert.Null(view.AuthFailedAt);

        account.Exchange.NetworksError = null;
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        view = await ViewAsync(host, account.Id);
        Assert.Null(view.LastError);
        Assert.Null(view.LastErrorAt);

        // What another read noted is not this read's to take away.
        await host.AccountMarks.MarkErrorAsync(account.Id, "Deposits are suspended.", false);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal("Deposits are suspended.", (await ViewAsync(host, account.Id)).LastError);
    }

    [Fact]
    public async Task What_the_server_ran_into_by_itself_is_not_written_on_the_account_unless_the_key_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.NetworksError = new HttpRequestException("connection refused");

        Assert.Equal("The exchange could not be reached.", await host.CatalogueReader.ReadInBackgroundAsync(account.Id));

        var view = await ViewAsync(host, account.Id);
        Assert.Null(view.LastError);
        Assert.Null(view.AuthFailedAt);
        Assert.NotEmpty(view.Catalogue);

        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        Assert.Contains("Invalid API-key.", await host.CatalogueReader.ReadInBackgroundAsync(account.Id));

        view = await ViewAsync(host, account.Id);
        Assert.Equal(host.Now, view.AuthFailedAt);
        Assert.StartsWith(CatalogueReader.ErrorPrefix, view.LastError);
        Assert.Contains("Invalid API-key.", view.LastError);
        // A read that works later does not undo it: only a saved key does.
        account.Exchange.NetworksError = null;
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.NotNull((await ViewAsync(host, account.Id)).AuthFailedAt);
    }

    [Fact]
    public async Task A_stored_key_that_cannot_be_read_stops_the_account_like_a_refused_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var callsBefore = account.Exchange.NetworkCalls;
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Credentials, "not what this server wrote"));

        var error = await host.CatalogueReader.ReadInBackgroundAsync(account.Id);

        Assert.Equal("The stored API key can't be read on this server. Enter the key again.", error);
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(host.Now, row.AuthFailedAt);
        Assert.Equal(CatalogueReader.ErrorPrefix + error, row.LastError);
        Assert.Equal(callsBefore, account.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task Only_a_read_nobody_waits_for_is_made_slowly()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "kraken");
        Assert.False(host.Exchanges.Created.Last().UnhurriedCatalogue);

        await host.CatalogueReader.ReadInBackgroundAsync(account.Id);
        Assert.True(host.Exchanges.Created.Last().UnhurriedCatalogue);

        await host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        Assert.False(host.Exchanges.Created.Last().UnhurriedCatalogue);

        await host.Accounts.AskAboutAssetAsync(Store, account.Id, "DOT");
        Assert.False(host.Exchanges.Created.Last().UnhurriedCatalogue);
    }

    [Fact]
    public async Task Looking_after_an_account_by_hand_is_announced_and_the_server_s_own_reads_are_not()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var changed = new List<string>();
        host.Accounts.Changed += changed.Add;

        await host.CatalogueReader.ReadInBackgroundAsync(account.Id);
        Assert.Empty(changed);

        await host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        Assert.Equal([Store], changed);
    }

    // ---- The refresh the server makes by itself -------------------------------------------------

    [Fact]
    public async Task Old_lists_of_accounts_that_can_receive_are_read_again_and_nothing_else()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host);
        var old = await host.AddAccountAsync(Store, label: "Old");
        var disabled = await host.AddAccountAsync(Store, "okx", enabled: false);
        var refused = await host.AddAccountAsync(Store, "bybit");
        await host.AccountMarks.MarkErrorAsync(refused.Id, "The key was refused.", true);
        // Its store is not known to the server any more.
        var orphan = await host.AddAccountAsync(Gone, "kucoin");
        host.Advance(CatalogueRefresher.MaxAge);
        var fresh = await host.AddAccountAsync(Store, "gate", label: "Fresh");
        old.Exchange.Offer("BTC", "bitcoin");

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        var view = await ViewAsync(host, old.Id);
        Assert.Equal(host.Now, view.CatalogueAt);
        Assert.Contains("BTC", Assets(view));
        Assert.True(host.Exchanges.Created.Last().UnhurriedCatalogue);
        Assert.Equal(2, old.Exchange.NetworkCalls);
        Assert.Equal(1, disabled.Exchange.NetworkCalls);
        Assert.Equal(1, refused.Exchange.NetworkCalls);
        Assert.Equal(1, orphan.Exchange.NetworkCalls);
        Assert.Equal(1, fresh.Exchange.NetworkCalls);

        // Nothing is old now.
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        host.Advance(CatalogueRefresher.MaxAge - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, await host.Refresher.RunOnceAsync());
        Assert.Equal(3, old.Exchange.NetworkCalls);
        Assert.Equal(2, fresh.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task A_store_that_cannot_be_asked_about_does_not_hold_up_the_accounts_of_the_others()
    {
        const string broken = "store-that-cannot-be-read";
        FaultyStores? stores = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var inner = (IStoreGateway)services.Last(d => d.ServiceType == typeof(IStoreGateway)).ImplementationInstance!;
            services.AddSingleton<IStoreGateway>(stores = new FaultyStores(inner));
        });
        PutStore(host);
        host.Stores.Put(new StoreData { Id = broken, StoreName = "Broken store" });
        // The accounts of the store that fails are the oldest: every pass meets them first.
        var first = await host.AddAccountAsync(broken, label: "First");
        var second = await host.AddAccountAsync(broken, "okx", label: "Second");
        host.Advance(TimeSpan.FromMinutes(1));
        var healthy = await host.AddAccountAsync(Store, "gate", label: "Healthy");
        host.Advance(CatalogueRefresher.MaxAge);
        stores!.Unreadable.Add(broken);

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        Assert.Equal(host.Now, (await ViewAsync(host, healthy.Id)).CatalogueAt);
        Assert.Equal(2, healthy.Exchange.NetworkCalls);
        Assert.Equal(1, first.Exchange.NetworkCalls);
        Assert.Equal(1, second.Exchange.NetworkCalls);
        // Asked once for the store, not once for each of its accounts, and said once.
        Assert.Equal(2, stores.Finds);
        var error = Assert.Single(host.Logs.Of<CatalogueRefresher>(), l => l.Level == LogLevel.Error);
        Assert.StartsWith($"Store {broken}: BTCPay Server could not be asked whether it still exists", error.Message);
        Assert.Contains($"Store {broken} cannot be read.", error.Exception);
        // Not knowing is not a failed read of the exchange: no wait is set for the accounts.
        Assert.Null(host.Refresher.NotBefore(first.Id));

        // Every pass asks again, quietly, and reads the others when they got old.
        host.Advance(CatalogueRefresher.Tick);
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        Assert.Equal(3, stores.Finds);
        host.Advance(FaultLog.RemindAfter - CatalogueRefresher.Tick);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(3, healthy.Exchange.NetworkCalls);
        Assert.Equal(2, host.Logs.Of<CatalogueRefresher>().Count(l => l.Level == LogLevel.Error));

        // The store can be read again: its accounts are read at the next pass.
        stores.Unreadable.Clear();
        host.Advance(CatalogueRefresher.Tick);
        Assert.Equal(2, await host.Refresher.RunOnceAsync());
        Assert.Equal(2, first.Exchange.NetworkCalls);
        Assert.Equal(2, second.Exchange.NetworkCalls);
        Assert.Equal(2, host.Logs.Of<CatalogueRefresher>().Count(l => l.Level == LogLevel.Error));
    }

    [Fact]
    public async Task A_question_about_a_store_that_gives_up_by_itself_does_not_end_the_pass()
    {
        const string slow = "store-that-answers-too-late";
        const string gaveUp = "The call took too long and was given up.";
        FaultyStores? stores = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var inner = (IStoreGateway)services.Last(d => d.ServiceType == typeof(IStoreGateway)).ImplementationInstance!;
            services.AddSingleton<IStoreGateway>(stores = new FaultyStores(inner));
        });
        PutStore(host);
        host.Stores.Put(new StoreData { Id = slow, StoreName = "Slow store" });
        var first = await host.AddAccountAsync(slow, label: "First");
        host.Advance(TimeSpan.FromMinutes(1));
        var healthy = await host.AddAccountAsync(Store, "gate", label: "Healthy");
        host.Advance(CatalogueRefresher.MaxAge);
        // The exception of a cancellation, although nobody told the server to stop.
        stores!.Unreadable.Add(slow);
        stores.Error = _ => new TaskCanceledException(gaveUp);

        Assert.Equal(1, await host.Refresher.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal(host.Now, (await ViewAsync(host, healthy.Id)).CatalogueAt);
        Assert.Equal(1, first.Exchange.NetworkCalls);
        var error = Assert.Single(host.Logs.Of<CatalogueRefresher>(), l => l.Level == LogLevel.Error);
        Assert.StartsWith($"Store {slow}: BTCPay Server could not be asked whether it still exists", error.Message);
        Assert.Contains(gaveUp, error.Exception);
    }

    [Fact]
    public async Task A_list_that_was_never_read_is_read_at_the_next_pass()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host);
        var account = await host.AddAccountAsync(Store, configure: e =>
        {
            e.Offer("USDT", "tron");
            e.NetworksError = new HttpRequestException("connection refused");
        });
        Assert.Null((await ViewAsync(host, account.Id)).CatalogueAt);
        account.Exchange.NetworksError = null;

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        var view = await ViewAsync(host, account.Id);
        Assert.Equal(host.Now, view.CatalogueAt);
        Assert.Equal(["USDT"], Assets(view));
        // The note of the failed first read went with the read that worked.
        Assert.Null(view.LastError);
    }

    [Fact]
    public async Task A_read_that_fails_is_tried_again_later_and_later_still()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host);
        var account = await host.AddAccountAsync(Store);
        host.Advance(CatalogueRefresher.MaxAge);
        account.Exchange.NetworksError = new HttpRequestException("connection refused");

        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(host.Now + CatalogueRefresher.FirstRetry, host.Refresher.NotBefore(account.Id));
        // The merchant is not shown what the server will try again anyway.
        Assert.Null((await ViewAsync(host, account.Id)).LastError);
        Assert.Equal(0, await host.Refresher.RunOnceAsync());

        host.Advance(CatalogueRefresher.FirstRetry);
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(host.Now + CatalogueRefresher.FirstRetry * 2, host.Refresher.NotBefore(account.Id));

        host.Advance(CatalogueRefresher.FirstRetry * 2 - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        account.Exchange.NetworksError = null;
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        Assert.Null(host.Refresher.NotBefore(account.Id));
        Assert.Equal(host.Now, (await ViewAsync(host, account.Id)).CatalogueAt);
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
    }

    [Fact]
    public async Task The_wait_between_tries_stops_growing()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.NetworksError = new HttpRequestException("connection refused");
        host.Advance(CatalogueRefresher.MaxAge);

        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(1, await host.Refresher.RunOnceAsync());
            var wait = host.Refresher.NotBefore(account.Id)!.Value - host.Now;
            Assert.InRange(wait, CatalogueRefresher.FirstRetry, CatalogueRefresher.MaxRetry);
            host.Advance(wait);
        }
        Assert.Equal(host.Now, host.Refresher.NotBefore(account.Id));
        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(host.Now + CatalogueRefresher.MaxRetry, host.Refresher.NotBefore(account.Id));
    }

    [Fact]
    public async Task An_account_whose_key_is_refused_is_left_alone_afterwards()
    {
        await using var host = await TestHost.CreateAsync(database);
        PutStore(host);
        var account = await host.AddAccountAsync(Store);
        host.Advance(CatalogueRefresher.MaxAge);
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");

        Assert.Equal(1, await host.Refresher.RunOnceAsync());
        Assert.Equal(host.Now, (await ViewAsync(host, account.Id)).AuthFailedAt);

        host.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await host.Refresher.RunOnceAsync());
        Assert.Null(host.Refresher.NotBefore(account.Id));
        Assert.Equal(2, account.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task An_exchange_asked_one_asset_at_a_time_is_asked_about_the_store_s_assets_by_the_refresh_too()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = PutStore(host);
        var account = await host.AddAccountAsync(Store, "kraken", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        Assert.Equal(["USDT"], Assets(await ViewAsync(host, account.Id)));
        StoreAssets.SetAccepted(store, "DOT", true);
        host.Advance(CatalogueRefresher.MaxAge);

        Assert.Equal(1, await host.Refresher.RunOnceAsync());

        Assert.Contains("DOT", account.Exchange.CatalogueReads[^1]!);
        Assert.Equal(["DOT", "USDT"], Assets(await ViewAsync(host, account.Id)));
    }
}
