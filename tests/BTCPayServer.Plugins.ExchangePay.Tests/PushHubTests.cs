using System.Collections.Concurrent;
using System.Net;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The push hub: which accounts get a push connection, what a message does, when a connection is closed,
/// and what happens when one fails. A push only makes the watcher read sooner, so every test that matters
/// for money ends at the deposit history.
/// </summary>
public sealed class PushHubTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-push";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    private static void BothAssets(FakeExchange exchange) => exchange.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX");

    /// <summary>A host whose accounts get pretend push clients.</summary>
    private async Task<TestHost> PushingHostAsync()
    {
        var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        return host;
    }

    /// <summary>A host with a push client factory the test scripts.</summary>
    private async Task<(TestHost Host, ScriptedFactory Factory)> ScriptedHostAsync(Action<IServiceCollection>? more = null)
    {
        var factory = new ScriptedFactory();
        var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<IPushClientFactory>(factory);
            more?.Invoke(services);
        });
        return (host, factory);
    }

    /// <summary>Lets a client end with an error and waits until the hub has taken note of it.</summary>
    private static async Task FailAsync(TestHost host, string accountKey, FakePushClient client, Exception error)
    {
        var work = host.PushHub.ClientTask(accountKey);
        Assert.NotNull(work);
        client.Fail(error);
        await work.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    private static ExchangeCredentials CredentialsOf(TestHost host, AccountData row) =>
        host.Get<ExchangeClientProvider>().GetOptions(row, ExchangeClientProvider.GetDescriptor(row), null).Credentials;

    // ---- Which accounts get a connection ------------------------------------------------------------

    [Fact]
    public async Task An_account_nobody_waits_on_gets_no_connection()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);

        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromHours(1));
        await host.PushHub.SyncAsync();

        Assert.Empty(host.Push.Created);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.Null(host.PushHub.ClientTask(account.AccountKey));
    }

    [Fact]
    public async Task An_account_an_invoice_waits_on_gets_one_connection_and_keeps_it()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        await host.PushHub.SyncAsync();

        var client = Assert.Single(host.Push.Created);
        Assert.Equal([account.AccountKey], host.PushHub.ActiveKeys);
        Assert.True(host.PushState.IsConnected(account.AccountKey));
        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.Contains(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Information && l.Message.Contains("push connection started"));

        // The same claim, looked at again and again: the connection stays the one it is.
        for (var i = 0; i < 5; i++)
        {
            host.Advance(PushHub.SyncInterval);
            await host.PushHub.SyncAsync();
        }
        Assert.Single(host.Push.Created);
        Assert.False(client.Stopped.IsCompleted);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Only_the_account_an_invoice_waits_on_is_connected()
    {
        await using var host = await PushingHostAsync();
        var busy = await host.AddAccountAsync(Store);
        var idle = await host.AddAccountAsync(Store);
        var other = await host.AddAccountAsync("store-push-other");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        var waitedOn = reservation.AccountKey == busy.AccountKey ? busy : idle;
        var free = waitedOn == busy ? idle : busy;

        await host.PushHub.SyncAsync();

        Assert.Single(host.Push.Created);
        Assert.Equal([waitedOn.AccountKey], host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(free.AccountKey));
        Assert.False(host.PushState.IsConnected(other.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Several_invoices_on_one_account_share_one_connection()
    {
        await using var host = await PushingHostAsync();
        await host.AddAccountAsync(Store, configure: BothAssets);
        await host.ReserveAsync(Store, "inv-1", "USDT");
        await host.PushHub.SyncAsync();
        // The claim is per asset, so a second invoice can wait on the same account with another asset.
        await host.ReserveAsync(Store, "inv-2", "USDC");

        await host.PushHub.SyncAsync();

        Assert.Single(host.Push.Created);
        Assert.Single(host.PushHub.ActiveKeys);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Two_stores_that_use_the_same_exchange_account_share_one_connection()
    {
        await using var host = await PushingHostAsync();
        var first = await host.AddAccountAsync("store-push-a", uid: "shared-push-1", configure: BothAssets);
        var second = await host.AddAccountAsync("store-push-b", uid: "shared-push-1", configure: BothAssets);
        Assert.Equal(first.AccountKey, second.AccountKey);
        await host.ReserveAsync("store-push-a", "inv-a", "USDT");
        await host.ReserveAsync("store-push-b", "inv-b", "USDC");

        await host.PushHub.SyncAsync();

        Assert.Single(host.Push.Created);
        Assert.Equal([first.AccountKey], host.PushHub.ActiveKeys);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_claim_that_has_no_address_yet_starts_no_connection()
    {
        await using var host = await PushingHostAsync();
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await using (var db = database.CreateContext())
        {
            await db.Reservations.Where(r => r.Id == reservation.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Address, (string?)null), TestContext.Current.CancellationToken);
        }

        await host.PushHub.SyncAsync();

        Assert.Empty(host.Push.Created);
        Assert.Empty(host.PushHub.ActiveKeys);
    }

    [Fact]
    public async Task An_account_whose_key_the_exchange_rejected_gets_no_connection()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.AccountMarks.MarkErrorAsync(account.View.Id, "The exchange rejected the API key.", authenticationFailed: true);

        await host.PushHub.SyncAsync();

        Assert.Empty(host.Push.Created);
        Assert.Empty(host.PushHub.ActiveKeys);
    }

    [Fact]
    public async Task An_exchange_or_region_without_push_is_asked_once_and_then_left_alone()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        // The factory answers "no push here", as it does for a region without a stream address.
        for (var i = 0; i < 6; i++)
        {
            await host.PushHub.SyncAsync();
            host.Advance(PushHub.SyncInterval);
        }

        Assert.Equal(1, factory.Calls);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);

        // Polling is all there is, at the store's pace.
        var reads = Reads(account);
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 2, Reads(account));
    }

    [Fact]
    public async Task An_exchange_that_has_no_push_client_is_not_even_asked_for_one()
    {
        var withoutPush = ExchangeRegistry.All.FirstOrDefault(d => d.CreatePushClient is null);
        Assert.SkipWhen(withoutPush is null, "Every exchange has a push client.");
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        await host.AddAccountAsync(Store, exchange: withoutPush!.Id);
        await host.ReserveAsync(Store, "inv-1");

        await host.PushHub.SyncAsync();
        await host.PushHub.SyncAsync();

        Assert.Equal(0, factory.Calls);
        Assert.Empty(host.PushHub.ActiveKeys);
    }

    [Fact]
    public async Task The_connection_is_built_from_the_account_it_is_for()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store, exchange: "okx");
        await host.ReserveAsync(Store, "inv-1");

        await host.PushHub.SyncAsync();

        var (descriptor, options) = Assert.Single(factory.Requests);
        Assert.Equal("okx", descriptor.Id);
        Assert.Equal(descriptor.Kind, options.Exchange);
        Assert.Equal(account.ApiKey, options.Credentials.ApiKey);
        var row = await host.AccountRowAsync(account.View.Id);
        Assert.Equal(row.Region, options.Region);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Of_two_accounts_on_one_exchange_account_the_enabled_one_with_a_working_key_is_used()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var older = await host.AddAccountAsync("store-push-a", uid: "shared-push-2");
        host.Advance(Second);
        var newer = await host.AddAccountAsync("store-push-b", uid: "shared-push-2");
        await host.ReserveAsync("store-push-b", "inv-b");

        // Both are fine: the older one comes first.
        await host.PushHub.SyncAsync();
        Assert.Equal(older.ApiKey, factory.Requests.Last().Options.Credentials.ApiKey);

        // The older one's key is rejected: the connection moves to the key that works.
        await host.AccountMarks.MarkErrorAsync(older.View.Id, "The exchange rejected the API key.", authenticationFailed: true);
        await host.PushHub.SyncAsync();
        Assert.Equal(2, factory.Calls);
        Assert.Equal(newer.ApiKey, factory.Requests.Last().Options.Credentials.ApiKey);
        Assert.True(((FakePushClient)factory.Clients[0]).Stopped.IsCompleted);
        Assert.False(((FakePushClient)factory.Clients[1]).Stopped.IsCompleted);
        Assert.Single(host.PushHub.ActiveKeys);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task The_real_factory_builds_a_client_exactly_where_the_exchange_and_the_region_have_a_stream()
    {
        await using var host = await TestHost.CreateAsync(database);
        var factory = new PushClientFactory(host.Get<IHttpClientFactory>(), host.Time);
        var credentials = new ExchangeCredentials("key-0123456789abcdef", "c2VjcmV0LTAxMjM0NTY3ODlhYmNkZWY=", "passphrase-0123");
        var built = 0;

        foreach (var descriptor in ExchangeRegistry.All)
        {
            foreach (var region in descriptor.Regions)
            {
                var options = new ExchangeConnectionOptions { Exchange = descriptor.Kind, Credentials = credentials, Region = region.Id };
                // Building a client opens nothing: a connection is made when it runs.
                var client = factory.Create(descriptor, options);
                var expected = descriptor.CreatePushClient is not null && region.WebSocketBase is not null;
                Assert.True(expected == client is not null, $"{descriptor.Id}/{region.Id}: expected {(expected ? "a" : "no")} push client.");
                if (client is null)
                    continue;
                built++;
                Assert.False(client.IsConnected);
                Assert.Null(client.LastError);
            }
        }

        Assert.True(built > 0);
        // What the descriptor says about push and whether it can build a client agree.
        Assert.All(ExchangeRegistry.All, d => Assert.Equal(d.Push != PushSupport.None, d.CreatePushClient is not null));
    }

    // ---- What a message does -----------------------------------------------------------------------

    [Fact]
    public async Task A_message_makes_the_watcher_read_the_account_at_once_and_once_more_a_little_later()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        // Reserving read the account, so the timer is not due.
        Assert.Equal(0, await host.WatchAsync());
        var reads = Reads(account);

        await client.SendAsync(new DepositHint("USDT"));

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads + 2, Reads(account));
        Assert.Equal(TimeSpan.FromSeconds(5), DepositFollowPolicy.FollowUpDelay);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task After_a_reconnect_one_read_catches_up()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        Assert.Equal(0, await host.WatchAsync());
        var reads = Reads(account);

        await client.SendAsync(DepositHint.Reconnected);

        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads + 1, Reads(account));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_message_reads_only_the_account_it_came_for()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var first = await host.AddAccountAsync("store-push-a");
        var second = await host.AddAccountAsync("store-push-b");
        await host.ReserveAsync("store-push-a", "inv-a");
        await host.ReserveAsync("store-push-b", "inv-b");
        await host.PushHub.SyncAsync();
        Assert.Equal(0, await host.WatchAsync());
        var (readsOfFirst, readsOfSecond) = (Reads(first), Reads(second));
        var clientOfSecond = (FakePushClient)factory.Clients[factory.Requests.FindIndex(r => r.Options.Credentials.ApiKey == second.ApiKey)];

        await clientOfSecond.SendAsync(new DepositHint("USDT"));

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(readsOfFirst, Reads(first));
        Assert.Equal(readsOfSecond + 1, Reads(second));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_burst_of_messages_is_one_reason_to_read()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        Assert.Equal(0, await host.WatchAsync());
        var reads = Reads(account);

        for (var i = 0; i < 50; i++)
            await client.SendAsync(new DepositHint("USDT"));

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads + 2, Reads(account));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_pushed_deposit_credits_nothing_until_the_history_shows_it()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        await host.WatchAsync();
        host.Advance(TimeSpan.FromSeconds(2));
        var deposit = host.Deposit("pushed-1", 25m);

        // The exchange pushes the whole record, but its history does not list the deposit.
        await client.SendAsync(new DepositHint("USDT", deposit));
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);

        // Now the history has it: it is credited, once, however many messages come.
        account.Exchange.Put(deposit);
        await client.SendAsync(new DepositHint("USDT", deposit));
        await client.SendAsync(new DepositHint("USDT", deposit));
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Single(await host.AllDepositsAsync());
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(25m, payment.Amount);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_message_for_an_account_nobody_waits_on_any_more_reads_nothing()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        var reads = Reads(account);
        await using (var db = database.CreateContext())
        {
            // Released, and its late window is over as well.
            await db.Reservations.Where(r => r.Id == reservation.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Active, false)
                .SetProperty(r => r.ReleasedAt, host.Now)
                .SetProperty(r => r.LateUntil, host.Now - Second), TestContext.Current.CancellationToken);
        }

        // The hub has not looked yet, so the connection is still open and a message still arrives.
        await client.SendAsync(new DepositHint("USDT"));

        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, Reads(account));

        await host.PushHub.SyncAsync();
        Assert.True(client.Stopped.IsCompleted);
    }

    // ---- When a connection is closed ----------------------------------------------------------------

    [Fact]
    public async Task The_connection_is_closed_when_nothing_is_open_on_the_account_any_more()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store, configure: BothAssets);
        var first = await host.ReserveAsync(Store, "inv-1", "USDT");
        var second = await host.ReserveAsync(Store, "inv-2", "USDC");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        // One of two claims goes: the account is still waited on.
        Assert.True(await host.Reservations.ReleaseAsync(first.Id));
        await host.PushHub.SyncAsync();
        Assert.False(client.Stopped.IsCompleted);
        Assert.True(host.PushState.IsConnected(account.AccountKey));

        Assert.True(await host.Reservations.ReleaseAsync(second.Id));
        await host.PushHub.SyncAsync();

        Assert.True(client.Stopped.IsCompleted);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.Contains(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Information && l.Message.Contains("push connection stopped"));
        Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);

        // The next invoice on the account opens a new one.
        await host.ReserveAsync(Store, "inv-3");
        await host.PushHub.SyncAsync();
        Assert.Equal(2, host.Push.Created.Count);
        Assert.True(host.PushState.IsConnected(account.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task The_connection_is_closed_when_the_exchange_rejects_the_key_and_opened_again_when_the_account_is_saved()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        // The watcher's own read is what finds the key rejected.
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015",
            "Invalid API-key, IP, or permissions for action.");
        host.Advance(DepositWatcher.PushedInterval);
        Assert.Equal(1, await host.WatchAsync());
        Assert.NotNull((await host.AccountRowAsync(account.View.Id)).AuthFailedAt);
        await host.PushHub.SyncAsync();

        Assert.True(client.Stopped.IsCompleted);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
        host.Advance(TimeSpan.FromMinutes(5));
        await host.PushHub.SyncAsync();
        Assert.Single(host.Push.Created);

        // The merchant saves the account again: reading and the connection come back.
        account.Exchange.DepositsError = null;
        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { Label = "Fixed" })).Ok);
        await host.PushHub.SyncAsync();

        Assert.Equal(2, host.Push.Created.Count);
        Assert.True(host.PushState.IsConnected(account.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_disabled_account_keeps_its_connection_while_a_payer_still_holds_its_address()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        await host.WatchAsync();

        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { Enabled = false })).Ok);
        await host.PushHub.SyncAsync();

        // The address is on the payer's screen: what arrives there must still be seen at once.
        Assert.False(client.Stopped.IsCompleted);
        Assert.Single(host.Push.Created);
        Assert.True(host.PushState.IsConnected(account.AccountKey));
        host.Advance(TimeSpan.FromSeconds(2));
        account.Exchange.Put(host.Deposit("to-disabled-1", 25m));
        await client.SendAsync(new DepositHint("USDT"));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);

        // No new invoice is given the account, and once the open one is done the connection goes.
        Assert.False((await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Ok);
        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        await host.PushHub.SyncAsync();
        Assert.True(client.Stopped.IsCompleted);
        Assert.Empty(host.PushHub.ActiveKeys);
        host.Advance(TimeSpan.FromMinutes(1));
        await host.PushHub.SyncAsync();
        Assert.Single(host.Push.Created);
    }

    [Fact]
    public async Task An_account_cannot_be_deleted_under_an_open_invoice_and_is_not_connected_once_it_is_gone()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        Assert.False((await host.Accounts.DeleteAsync(Store, account.View.Id)).Ok);
        await host.PushHub.SyncAsync();
        Assert.False(client.Stopped.IsCompleted);

        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        Assert.True((await host.Accounts.DeleteAsync(Store, account.View.Id)).Ok);
        await host.PushHub.SyncAsync();

        Assert.True(client.Stopped.IsCompleted);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
        host.Advance(TimeSpan.FromMinutes(1));
        await host.PushHub.SyncAsync();
        Assert.Single(host.Push.Created);
    }

    [Fact]
    public async Task Deleting_the_account_a_shared_connection_was_built_from_moves_it_to_the_other_store_s_key()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var older = await host.AddAccountAsync("store-push-a", uid: "shared-push-3");
        host.Advance(Second);
        var newer = await host.AddAccountAsync("store-push-b", uid: "shared-push-3");
        await host.ReserveAsync("store-push-b", "inv-b");
        await host.PushHub.SyncAsync();
        Assert.Equal(older.ApiKey, Assert.Single(factory.Requests).Options.Credentials.ApiKey);

        // Store A has nothing open, so its account can go, and with it the key the connection was using.
        Assert.True((await host.Accounts.DeleteAsync("store-push-a", older.View.Id)).Ok);
        await host.PushHub.SyncAsync();

        Assert.True(((FakePushClient)factory.Clients[0]).Stopped.IsCompleted);
        Assert.Equal(2, factory.Calls);
        Assert.Equal(newer.ApiKey, factory.Requests[1].Options.Credentials.ApiKey);
        Assert.Equal([newer.AccountKey], host.PushHub.ActiveKeys);
        Assert.True(host.PushState.IsConnected(newer.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_new_key_replaces_the_connection_and_a_new_label_does_not()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store, uid: "rekeyed-push-1");
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { Label = "Main desk" })).Ok);
        await host.PushHub.SyncAsync();
        Assert.Equal(1, factory.Calls);

        var newKey = "key-new-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(newKey, new FakeExchange { Uid = "rekeyed-push-1" }.Offer("USDT", "tron", "TRX"));
        var saved = await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate
        {
            ApiKey = newKey,
            ApiSecret = "secret-new-" + Guid.NewGuid().ToString("N")
        });
        Assert.True(saved.Ok, string.Join(" ", saved.Errors));
        await host.PushHub.SyncAsync();

        Assert.Equal(2, factory.Calls);
        Assert.True(((FakePushClient)factory.Clients[0]).Stopped.IsCompleted);
        Assert.Equal(newKey, factory.Requests[1].Options.Credentials.ApiKey);
        Assert.False(((FakePushClient)factory.Clients[1]).Stopped.IsCompleted);
        Assert.Single(host.PushHub.ActiveKeys);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Shutting_down_closes_every_connection()
    {
        await using var host = await PushingHostAsync();
        var first = await host.AddAccountAsync("store-push-a");
        var second = await host.AddAccountAsync("store-push-b");
        await host.ReserveAsync("store-push-a", "inv-a");
        await host.ReserveAsync("store-push-b", "inv-b");
        await host.PushHub.SyncAsync();
        Assert.Equal(2, host.Push.Created.Count);

        await host.PushHub.StopAllAsync();

        Assert.All(host.Push.Created, c => Assert.True(c.Stopped.IsCompleted));
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(first.AccountKey));
        Assert.False(host.PushState.IsConnected(second.AccountKey));
        Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_service_connects_when_it_starts_and_closes_every_connection_when_it_stops()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var created = new TaskCompletionSource<FakePushClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, _) =>
        {
            var client = new FakePushClient();
            created.TrySetResult(client);
            return client;
        };
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        await host.PushHub.StartAsync(TestContext.Current.CancellationToken);
        var client = await created.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        await host.PushHub.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(client.Stopped.IsCompleted);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.False(host.PushState.IsConnected(account.AccountKey));
    }

    [Fact]
    public async Task A_pass_that_fails_does_not_end_the_service()
    {
        var flaky = new FlakyDatabase(database.Factory);
        var (host, factory) = await ScriptedHostAsync(services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        await using var _ = host;
        var created = new TaskCompletionSource<FakePushClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, _) =>
        {
            var client = new FakePushClient();
            created.TrySetResult(client);
            return client;
        };
        await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.PushHub.LoopPause = TimeSpan.FromMilliseconds(20);
        flaky.FailNext = 3;

        await host.PushHub.StartAsync(TestContext.Current.CancellationToken);
        var client = await created.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(0, flaky.FailNext);
        Assert.Equal(3, host.Logs.Of<PushHub>().Count(l => l.Level == LogLevel.Error && l.Message.Contains("Updating the push connections failed")));
        await host.PushHub.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(client.Stopped.IsCompleted);
    }

    // ---- A connection that fails ------------------------------------------------------------------

    [Fact]
    public async Task A_client_that_gives_up_is_started_again_after_a_pause()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        await FailAsync(host, account.AccountKey, client, new InvalidOperationException("The stream could not be read."));

        Assert.False(host.PushState.IsConnected(account.AccountKey));
        Assert.Equal("Unexpected error (InvalidOperationException).", host.PushState.LastError(account.AccountKey));
        var warning = Assert.Single(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Warning);
        Assert.Contains("the push connection ended", warning.Message);
        Assert.Contains(account.View.Id, warning.Message);
        Assert.Null(warning.Exception);

        // The hub sees it at its next look and waits before it tries again.
        await host.PushHub.SyncAsync();
        Assert.Single(host.Push.Created);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.Equal("Unexpected error (InvalidOperationException).", host.PushState.LastError(account.AccountKey));
        host.Advance(PushHub.RestartPause - Second);
        await host.PushHub.SyncAsync();
        Assert.Single(host.Push.Created);

        host.Advance(Second);
        await host.PushHub.SyncAsync();

        Assert.Equal(2, host.Push.Created.Count);
        Assert.Equal([account.AccountKey], host.PushHub.ActiveKeys);
        Assert.True(host.PushState.IsConnected(account.AccountKey));
        Assert.Equal(TimeSpan.FromSeconds(5), PushHub.RestartPause);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task What_a_client_ended_with_stays_known_until_a_connection_works_again()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new HttpRequestException("No route to host"));
        await host.PushHub.SyncAsync();
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        var next = host.Push.Created.Last();

        // The new client is still trying to connect: the reason the last one ended is what there is to say.
        next.IsConnected = false;
        Assert.Equal("The exchange could not be reached.", host.PushState.LastError(account.AccountKey));

        // It reports a problem of its own: that is the newer one.
        next.LastError = "The server returned status code '503' when status code '101' was expected.";
        Assert.Equal("The server returned status code '503' when status code '101' was expected.", host.PushState.LastError(account.AccountKey));

        // It connects: all is well, and stays well when the connection is later replaced without an error.
        next.LastError = null;
        next.IsConnected = true;
        await next.SendAsync(DepositHint.Reconnected);
        Assert.Null(host.PushState.LastError(account.AccountKey));
        next.IsConnected = false;
        Assert.Null(host.PushState.LastError(account.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Every_further_end_in_a_row_doubles_the_pause_and_a_working_connection_resets_it()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        // First end: 5 seconds.
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("one"));
        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromSeconds(5));
        await host.PushHub.SyncAsync();
        Assert.Equal(2, host.Push.Created.Count);

        // Second end without a message in between: 10 seconds.
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("two"));
        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromSeconds(9));
        await host.PushHub.SyncAsync();
        Assert.Equal(2, host.Push.Created.Count);
        host.Advance(Second);
        await host.PushHub.SyncAsync();
        Assert.Equal(3, host.Push.Created.Count);

        // Third: 20 seconds.
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("three"));
        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromSeconds(19));
        await host.PushHub.SyncAsync();
        Assert.Equal(3, host.Push.Created.Count);
        host.Advance(Second);
        await host.PushHub.SyncAsync();
        Assert.Equal(4, host.Push.Created.Count);

        // This one works, then ends: the count starts again.
        await host.Push.Created.Last().SendAsync(new DepositHint("USDT"));
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("four"));
        await host.PushHub.SyncAsync();
        host.Advance(TimeSpan.FromSeconds(5));
        await host.PushHub.SyncAsync();
        Assert.Equal(5, host.Push.Created.Count);

        await host.PushHub.StopAllAsync();
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 80)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]
    [InlineData(8, 300)]
    [InlineData(1000, 300)]
    [InlineData(int.MaxValue, 300)]
    public void The_pause_grows_up_to_five_minutes(int timesInARow, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), PushHub.PauseAfter(timesInARow));
        Assert.Equal(TimeSpan.FromMinutes(5), PushHub.MaxRestartPause);
    }

    [Fact]
    public async Task A_client_that_ends_without_an_error_is_started_again_too()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, _) => new ScriptedClient((_, _) => end.Task) { IsConnected = true };
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var work = host.PushHub.ClientTask(account.AccountKey)!;
        ((ScriptedClient)factory.Clients[0]).IsConnected = false;

        end.SetResult();
        await work.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal("The connection ended without an error.", host.PushState.LastError(account.AccountKey));
        Assert.Single(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Warning && l.Message.Contains("the push connection ended"));
        await host.PushHub.SyncAsync();
        Assert.Equal(1, factory.Calls);
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        Assert.Equal(2, factory.Calls);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_client_that_fails_while_it_is_being_closed_leaves_nothing_behind()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new ScriptedClient(async (_, stop) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            catch (OperationCanceledException)
            {
                throw new ObjectDisposedException("socket");
            }
        }) { IsConnected = true };
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        await host.PushHub.SyncAsync();

        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task When_the_invoice_is_done_during_the_pause_nothing_is_started_and_nothing_is_left()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();
        Assert.NotNull(host.PushState.LastError(account.AccountKey));

        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        host.Advance(PushHub.MaxRestartPause);
        await host.PushHub.SyncAsync();

        Assert.Single(host.Push.Created);
        Assert.Empty(host.PushHub.ActiveKeys);
        Assert.Null(host.PushState.LastError(account.AccountKey));

        // A later invoice starts afresh: at once, and after a first end with the shortest pause.
        await host.ReserveAsync(Store, "inv-2");
        await host.PushHub.SyncAsync();
        Assert.Equal(2, host.Push.Created.Count);
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("gone again"));
        await host.PushHub.SyncAsync();
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        Assert.Equal(3, host.Push.Created.Count);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Shutting_down_during_a_pause_forgets_the_account_s_last_problem()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();

        await host.PushHub.StopAllAsync();

        Assert.Null(host.PushState.LastError(account.AccountKey));
        Assert.Empty(host.PushHub.ActiveKeys);
    }

    [Fact]
    public async Task A_new_key_is_connected_at_once_whatever_the_old_key_s_connection_did()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store, uid: "rekeyed-push-2");
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        for (var i = 0; i < 4; i++)
        {
            await FailAsync(host, account.AccountKey, (FakePushClient)factory.Clients.Last(), new InvalidOperationException("no"));
            await host.PushHub.SyncAsync();
            host.Advance(PushHub.PauseAfter(i + 1));
            await host.PushHub.SyncAsync();
        }
        Assert.Equal(5, factory.Calls);
        await FailAsync(host, account.AccountKey, (FakePushClient)factory.Clients.Last(), new InvalidOperationException("no"));

        var newKey = "key-new-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(newKey, new FakeExchange { Uid = "rekeyed-push-2" }.Offer("USDT", "tron", "TRX"));
        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { ApiKey = newKey, ApiSecret = "secret-new-0123456789" })).Ok);
        await host.PushHub.SyncAsync();

        Assert.Equal(6, factory.Calls);
        Assert.Equal(newKey, factory.Requests.Last().Options.Credentials.ApiKey);
        Assert.True(host.PushState.IsConnected(account.AccountKey));
        Assert.Null(host.PushState.LastError(account.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_new_key_ends_the_pause_that_the_old_key_s_connection_earned()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store, uid: "rekeyed-push-3");
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        // Three ends in a row, and the hub has taken the last client away: twenty seconds until the next start.
        for (var i = 0; i < 3; i++)
        {
            await FailAsync(host, key, (FakePushClient)factory.Clients.Last(), new HttpRequestException("No route to host"));
            await host.PushHub.SyncAsync();
            if (i < 2)
            {
                host.Advance(PushHub.PauseAfter(i + 1));
                await host.PushHub.SyncAsync();
            }
        }
        Assert.Equal(3, factory.Calls);
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 3, host.Now + TimeSpan.FromSeconds(20)), host.PushHub.Snapshot(key));
        Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));

        // A look during the pause changes nothing as long as the key is the old one.
        host.Advance(Second);
        await host.PushHub.SyncAsync();
        Assert.Equal(3, factory.Calls);

        var newKey = "key-new-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(newKey, new FakeExchange { Uid = "rekeyed-push-3" }.Offer("USDT", "tron", "TRX"));
        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { ApiKey = newKey, ApiSecret = "secret-new-0123456789" })).Ok);
        await host.PushHub.SyncAsync();

        // The new key's client runs at once, and nothing of the old key's ends is held against it.
        Assert.Equal(4, factory.Calls);
        Assert.Equal(newKey, factory.Requests.Last().Options.Credentials.ApiKey);
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        Assert.True(host.PushState.IsConnected(key));
        Assert.Null(host.PushState.LastError(key));
        // Its own first end is a first end.
        await FailAsync(host, key, (FakePushClient)factory.Clients.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 1, host.Now + PushHub.RestartPause), host.PushHub.Snapshot(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_factory_that_fails_costs_the_connection_and_nothing_else()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, options) => throw new InvalidOperationException(
            $"wss://stream.example/ws?key={options.Credentials.ApiKey}&secret={options.Credentials.ApiSecret}");
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var row = await host.AccountRowAsync(account.View.Id);
        var credentials = CredentialsOf(host, row);

        for (var i = 0; i < 4; i++)
        {
            await host.PushHub.SyncAsync();
            host.Advance(PushHub.SyncInterval);
        }

        // Said once, without what the error carried, and not tried again every few seconds.
        Assert.Equal(1, factory.Calls);
        var warning = Assert.Single(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
        Assert.Contains("no push connection (Unexpected error (InvalidOperationException).)", warning.Message);
        Assert.DoesNotContain(credentials.ApiKey, host.Logs.Everything);
        Assert.DoesNotContain(credentials.ApiSecret, host.Logs.Everything);
        Assert.Empty(host.PushHub.ActiveKeys);

        // The deposit is found by the timer.
        account.Exchange.Put(host.Deposit("polled-1", 25m));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
    }

    // ---- Where a connection stands ------------------------------------------------------------------

    [Fact]
    public async Task The_state_of_a_connection_follows_what_the_hub_did_last()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        var notNeeded = new PushSnapshot(PushPhase.NotNeeded, 0, null);

        Assert.Equal(notNeeded, host.PushHub.Snapshot(key));
        Assert.Equal(notNeeded, host.PushHub.Snapshot("binance:nobody"));
        var reservation = await host.ReserveAsync(Store, "inv-1");
        // An invoice waits, but the hub has not looked yet.
        Assert.Equal(notNeeded, host.PushHub.Snapshot(key));

        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        // Running says that a client runs, not that it is connected.
        host.Push.Created.Last().IsConnected = false;
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));

        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        // Asking changes nothing: the client is there until the hub looks.
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        Assert.Equal([key], host.PushHub.ActiveKeys);
        await host.PushHub.SyncAsync();
        Assert.Equal(notNeeded, host.PushHub.Snapshot(key));

        await host.ReserveAsync(Store, "inv-2");
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        await host.PushHub.StopAllAsync();
        Assert.Equal(notNeeded, host.PushHub.Snapshot(key));
    }

    [Fact]
    public async Task A_client_that_gave_up_is_counted_at_once_and_gets_the_time_of_its_next_start_at_the_hub_s_next_look()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));

        // Ended, and the hub has not looked: the end counts, when the next client starts is open.
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 1, null), host.PushHub.Snapshot(key));
        host.Advance(TimeSpan.FromSeconds(3));
        await host.PushHub.SyncAsync();
        // The pause runs from the look that took the client away.
        var paused = new PushSnapshot(PushPhase.Paused, 1, host.Now + PushHub.RestartPause);
        Assert.Equal(paused, host.PushHub.Snapshot(key));

        // Looks during the pause move nothing.
        host.Advance(PushHub.RestartPause - Second);
        await host.PushHub.SyncAsync();
        Assert.Equal(paused, host.PushHub.Snapshot(key));

        // The next client runs. Until a message comes through, the end before it is still the last word.
        host.Advance(Second);
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Running, 1, null), host.PushHub.Snapshot(key));
        await host.Push.Created.Last().SendAsync(new DepositHint("USDT"));
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_second_and_a_third_end_in_a_row_are_counted_and_each_doubles_the_pause()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        for (var times = 1; times <= 3; times++)
        {
            await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
            Assert.Equal(new PushSnapshot(PushPhase.Paused, times, null), host.PushHub.Snapshot(key));
            await host.PushHub.SyncAsync();
            var pause = TimeSpan.FromSeconds(5 * (1 << (times - 1)));
            Assert.Equal(new PushSnapshot(PushPhase.Paused, times, host.Now + pause), host.PushHub.Snapshot(key));
            Assert.Equal(PushHub.PauseAfter(times), pause);

            // One second early nothing starts; on time the next client does, with the row of ends unbroken.
            host.Advance(pause - Second);
            await host.PushHub.SyncAsync();
            Assert.Equal(times, host.Push.Created.Count);
            Assert.Equal(PushPhase.Paused, host.PushHub.Snapshot(key).Phase);
            host.Advance(Second);
            await host.PushHub.SyncAsync();
            Assert.Equal(times + 1, host.Push.Created.Count);
            Assert.Equal(new PushSnapshot(PushPhase.Running, times, null), host.PushHub.Snapshot(key));
        }

        // A message ends the row: the next end is a first one again.
        await host.Push.Created.Last().SendAsync(DepositHint.Reconnected);
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 1, host.Now + PushHub.RestartPause), host.PushHub.Snapshot(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_client_that_connects_the_way_the_real_one_does_leaves_nothing_of_the_old_problem()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        Assert.Equal(0, await host.WatchAsync());
        var reads = Reads(account);
        await FailAsync(host, key, host.Push.Created.Last(), new HttpRequestException("No route to host"));
        await host.PushHub.SyncAsync();
        Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));

        // The real client says "connected, catch up" after every connect. So does the next one here.
        host.Push.HintOnConnect = true;
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        var work = host.PushHub.ClientTask(key);
        Assert.NotNull(work);
        await host.Push.Created.Last().SendAsync(new DepositHint("USDT"));

        Assert.Equal(2, host.Push.Created.Count);
        Assert.True(host.PushState.IsConnected(key));
        Assert.Null(host.PushState.LastError(key));
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        // The connect is one reason to read, the message another with its follow-up.
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 2, Reads(account));

        // Its own end is a first one again.
        await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 1, null), host.PushHub.Snapshot(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_client_that_was_started_again_and_has_not_connected_still_shows_the_old_problem()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        // The second client never gets through: it runs, unconnected, and says nothing.
        factory.OnCreate = (_, _) => new FakePushClient { IsConnected = factory.Calls == 1 };
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, key, (FakePushClient)factory.Clients.Last(), new HttpRequestException("No route to host"));
        await host.PushHub.SyncAsync();
        host.Advance(PushHub.RestartPause);

        await host.PushHub.SyncAsync();

        Assert.Equal(2, factory.Calls);
        Assert.False(host.PushState.IsConnected(key));
        Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));
        Assert.Equal(new PushSnapshot(PushPhase.Running, 1, null), host.PushHub.Snapshot(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task An_account_no_client_could_be_built_for_is_shown_as_unavailable_while_an_invoice_waits()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var quiet = await host.AddAccountAsync("store-push-a");
        var broken = await host.AddAccountAsync("store-push-b");
        factory.OnCreate = (_, options) => options.Credentials.ApiKey == broken.ApiKey
            ? throw new InvalidOperationException("no stream")
            : null;
        var first = await host.ReserveAsync("store-push-a", "inv-a");
        var second = await host.ReserveAsync("store-push-b", "inv-b");

        await host.PushHub.SyncAsync();

        // No push here, or a factory that failed: either way there is no client and nothing is counted.
        Assert.Equal(new PushSnapshot(PushPhase.Unavailable, 0, null), host.PushHub.Snapshot(quiet.AccountKey));
        Assert.Equal(new PushSnapshot(PushPhase.Unavailable, 0, null), host.PushHub.Snapshot(broken.AccountKey));
        Assert.Empty(host.PushHub.ActiveKeys);

        Assert.True(await host.Reservations.ReleaseAsync(first.Id));
        Assert.True(await host.Reservations.ReleaseAsync(second.Id));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(quiet.AccountKey));
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(broken.AccountKey));
    }

    [Fact]
    public async Task What_stood_in_the_way_of_a_client_is_the_account_s_last_problem()
    {
        const string unreadable = "The stored API key can't be read on this server. Enter the key again.";
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        var first = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, key, (FakePushClient)factory.Clients.Last(), new HttpRequestException("No route to host"));
        await host.PushHub.SyncAsync();
        Assert.Equal(PushPhase.Paused, host.PushHub.Snapshot(key).Phase);
        Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));

        // The next client cannot be built. That is the newer problem, and the one a page that says "no
        // connection could be set up" has to name: not what the client before ended with.
        factory.OnCreate = (_, _) => throw new AccountUnavailableException(unreadable);
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Unavailable, 0, null), host.PushHub.Snapshot(key));
        Assert.Equal(unreadable, host.PushState.LastError(key));

        // Nothing waits on the account any more: there is nothing left to say about a connection.
        Assert.True(await host.Reservations.ReleaseAsync(first.Id));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(key));
        Assert.Null(host.PushState.LastError(key));

        // An account that had no client before is told why it gets none, without what the error carried.
        factory.OnCreate = (_, options) => throw new InvalidOperationException(
            $"wss://stream.example/ws?key={options.Credentials.ApiKey}&secret={options.Credentials.ApiSecret}");
        var second = await host.ReserveAsync(Store, "inv-2");
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Unavailable, 0, null), host.PushHub.Snapshot(key));
        Assert.Equal("Unexpected error (InvalidOperationException).", host.PushState.LastError(key));

        // The factory works again for the next invoice: the client that runs has no problem to tell.
        Assert.True(await host.Reservations.ReleaseAsync(second.Id));
        await host.PushHub.SyncAsync();
        factory.OnCreate = (_, _) => new FakePushClient();
        await host.ReserveAsync(Store, "inv-3");
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        Assert.Null(host.PushState.LastError(key));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task What_ends_a_pause_for_good_also_ends_the_count()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();
        Assert.Equal(PushPhase.Paused, host.PushHub.Snapshot(key).Phase);

        // The invoice is done during the pause.
        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(key));

        // The next invoice starts a client at once, and its end is a first one.
        await host.ReserveAsync(Store, "inv-2");
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(key));
        await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
        await host.PushHub.SyncAsync();
        Assert.Equal(new PushSnapshot(PushPhase.Paused, 1, host.Now + PushHub.RestartPause), host.PushHub.Snapshot(key));

        // Shutting down during a pause.
        await host.PushHub.StopAllAsync();
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(key));
    }

    [Fact]
    public async Task While_the_hub_takes_a_client_away_its_end_is_never_counted_twice()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        // Pages ask at any moment. Two readers ask without a break while the hub takes one client after the
        // other away; every end below is the first of its row, so no answer may ever count more than one.
        using var done = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
        {
            var most = 0;
            while (!done.IsCancellationRequested)
                most = Math.Max(most, host.PushHub.Snapshot(key).EndedInARow);
            return most;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            for (var round = 0; round < 40; round++)
            {
                await FailAsync(host, key, host.Push.Created.Last(), new InvalidOperationException("gone"));
                await host.PushHub.SyncAsync();
                host.Advance(PushHub.RestartPause);
                await host.PushHub.SyncAsync();
                // A message ends the row.
                await host.Push.Created.Last().SendAsync(new DepositHint("USDT"));
            }
        }
        finally
        {
            done.Cancel();
        }

        Assert.Equal(41, host.Push.Created.Count);
        Assert.All(await Task.WhenAll(readers), most => Assert.Equal(1, most));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task That_no_client_can_be_built_is_said_once_for_each_problem_and_not_once_for_each_invoice()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        Exception? failure = new InvalidOperationException("no stream");
        factory.OnCreate = (_, _) => failure is null ? new FakePushClient() : throw failure;
        var account = await host.AddAccountAsync(Store, uid: "rekeyed-push-5");
        var key = account.AccountKey;
        var invoices = 0;
        List<string> Said() => host.Logs.Of<PushHub>().Where(l => l.Level >= LogLevel.Warning).Select(l => l.Message).ToList();

        // An invoice comes, the hub looks twice, the invoice is done, the hub looks again.
        async Task InvoiceAsync(PushPhase expected)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + ++invoices);
            await host.PushHub.SyncAsync();
            await host.PushHub.SyncAsync();
            Assert.Equal(expected, host.PushHub.Snapshot(key).Phase);
            Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
            await host.PushHub.SyncAsync();
            Assert.Equal(PushPhase.NotNeeded, host.PushHub.Snapshot(key).Phase);
        }

        // Three invoices, one after the other. The factory is asked for each; the problem is the same one.
        for (var i = 1; i <= 3; i++)
        {
            await InvoiceAsync(PushPhase.Unavailable);
            Assert.Equal(i, factory.Calls);
        }
        Assert.Contains("no push connection (Unexpected error (InvalidOperationException).)", Assert.Single(Said()));

        // Another problem is said, once.
        failure = new HttpRequestException("Connection refused");
        await InvoiceAsync(PushPhase.Unavailable);
        await InvoiceAsync(PushPhase.Unavailable);
        Assert.Equal(5, factory.Calls);
        Assert.Equal(2, Said().Count);
        Assert.Contains("no push connection (The exchange could not be reached.)", Said()[1]);

        // The first problem comes back: it is not the one that was said last.
        failure = new InvalidOperationException("no stream");
        await InvoiceAsync(PushPhase.Unavailable);
        Assert.Equal(3, Said().Count);
        Assert.Contains("(Unexpected error (InvalidOperationException).)", Said()[2]);

        // A client could be built for one invoice. When it cannot the next time, that is news again.
        failure = null;
        await InvoiceAsync(PushPhase.Running);
        failure = new InvalidOperationException("no stream");
        await InvoiceAsync(PushPhase.Unavailable);
        await InvoiceAsync(PushPhase.Unavailable);
        Assert.Equal(4, Said().Count);

        // The same fault with another key is said for that key.
        var newKey = "key-new-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(newKey, new FakeExchange { Uid = "rekeyed-push-5" }.Offer("USDT", "tron", "TRX"));
        Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { ApiKey = newKey, ApiSecret = "secret-new-0123456789" })).Ok);
        await InvoiceAsync(PushPhase.Unavailable);
        await InvoiceAsync(PushPhase.Unavailable);
        Assert.Equal(5, Said().Count);
        Assert.All(Said(), message => Assert.Contains("no push connection", message));
        Assert.Equal(11, factory.Calls);

        // Where the exchange simply has no push, there never was anything to say.
        failure = null;
        factory.OnCreate = (_, _) => null;
        await InvoiceAsync(PushPhase.Unavailable);
        Assert.Equal(5, Said().Count);
    }

    // ---- A client that is slow to stop --------------------------------------------------------------

    /// <summary>A client that, told to stop, says so and then takes until <paramref name="release"/> to end.</summary>
    private static ScriptedClient SlowToStop(TaskCompletionSource told, Task release) => new(async (_, stop) =>
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stop);
        }
        catch (OperationCanceledException)
        {
            told.TrySetResult();
        }
        await release;
    }) { IsConnected = true };

    [Fact]
    public async Task A_client_that_is_slow_to_stop_holds_up_no_other_account()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var slow = await host.AddAccountAsync("store-push-a");
        var other = await host.AddAccountAsync("store-push-b");
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, options) => options.Credentials.ApiKey == slow.ApiKey ? SlowToStop(told, release.Task) : new FakePushClient();
        host.PushHub.StopPatience = TimeSpan.FromMinutes(1);
        try
        {
            var first = await host.ReserveAsync("store-push-a", "inv-a");
            await host.PushHub.SyncAsync();
            Assert.Equal([slow.AccountKey], host.PushHub.ActiveKeys);
            Assert.True(await host.Reservations.ReleaseAsync(first.Id));
            var second = await host.ReserveAsync("store-push-b", "inv-b");

            // One look tells the slow client to stop and starts the other account's client. It is over
            // long before the slow client has ended.
            var farewell = await host.PushHub.LookAsync(TestContext.Current.CancellationToken)
                .WaitAsync(Patience / 2, TestContext.Current.CancellationToken);

            await told.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
            Assert.False(farewell.IsCompleted);
            Assert.Equal([other.AccountKey], host.PushHub.ActiveKeys);
            Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(other.AccountKey));
            Assert.True(host.PushState.IsConnected(other.AccountKey));
            // The slow one is no client of its account any more, whatever it still does.
            Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(slow.AccountKey));
            Assert.False(host.PushState.IsConnected(slow.AccountKey));
            Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Message.Contains("push connection stopped"));

            // The next look is not held up either: the other account's invoice is done and its client stops.
            Assert.True(await host.Reservations.ReleaseAsync(second.Id));
            var quick = await host.PushHub.LookAsync(TestContext.Current.CancellationToken)
                .WaitAsync(Patience / 2, TestContext.Current.CancellationToken);
            await quick.WaitAsync(Patience, TestContext.Current.CancellationToken);
            Assert.True(((FakePushClient)factory.Clients.Last()).Stopped.IsCompleted);
            Assert.Empty(host.PushHub.ActiveKeys);
            Assert.Single(host.Logs.Of<PushHub>(), l => l.Message.Contains("push connection stopped"));
            Assert.False(farewell.IsCompleted);

            // The slow client ends at last.
            release.SetResult();
            await farewell.WaitAsync(Patience, TestContext.Current.CancellationToken);
            Assert.Equal(2, host.Logs.Of<PushHub>().Count(l => l.Level == LogLevel.Information && l.Message.Contains("push connection stopped")));
            Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task The_service_keeps_looking_while_a_client_is_slow_to_stop()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        var slow = await host.AddAccountAsync("store-push-a");
        await host.AddAccountAsync("store-push-b");
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherRuns = new TaskCompletionSource<FakePushClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, options) =>
        {
            if (options.Credentials.ApiKey == slow.ApiKey)
            {
                slowRuns.TrySetResult();
                return SlowToStop(told, release.Task);
            }
            var client = new FakePushClient();
            otherRuns.TrySetResult(client);
            return client;
        };
        host.PushHub.LoopPause = TimeSpan.FromMilliseconds(20);
        host.PushHub.StopPatience = TimeSpan.FromMinutes(1);
        try
        {
            var first = await host.ReserveAsync("store-push-a", "inv-a");
            await host.PushHub.StartAsync(TestContext.Current.CancellationToken);
            await slowRuns.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
            Assert.True(await host.Reservations.ReleaseAsync(first.Id));
            await told.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

            // The slow client is still closing its connection. An invoice on the other account gets its
            // connection at the service's next look all the same.
            await host.ReserveAsync("store-push-b", "inv-b");
            var other = await otherRuns.Task.WaitAsync(Patience / 2, TestContext.Current.CancellationToken);
            Assert.False(release.Task.IsCompleted);
            Assert.False(other.Stopped.IsCompleted);

            // Shutting down waits for the slow one too, now that it ends.
            release.SetResult();
            await host.PushHub.StopAsync(TestContext.Current.CancellationToken);
            Assert.True(other.Stopped.IsCompleted);
            Assert.Empty(host.PushHub.ActiveKeys);
            Assert.Equal(2, host.Logs.Of<PushHub>().Count(l => l.Level == LogLevel.Information && l.Message.Contains("push connection stopped")));
            Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_shutdown_tells_every_client_to_stop_at_once_and_waits_for_all_of_them_together()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        // Each of the three clients ends only when all three have been told to stop.
        var told = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnCreate = (_, _) => new ScriptedClient(async (_, stop) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            catch (OperationCanceledException)
            {
                if (Interlocked.Increment(ref told) == 3)
                    all.TrySetResult();
            }
            await all.Task;
        }) { IsConnected = true };
        try
        {
            foreach (var store in new[] { "store-push-a", "store-push-b", "store-push-c" })
            {
                await host.AddAccountAsync(store);
                await host.ReserveAsync(store, "inv-" + store);
            }
            await host.PushHub.SyncAsync();
            Assert.Equal(3, host.PushHub.ActiveKeys.Count);

            await host.PushHub.StopAllAsync().WaitAsync(Patience / 2, TestContext.Current.CancellationToken);

            Assert.Equal(3, Volatile.Read(ref told));
            Assert.Empty(host.PushHub.ActiveKeys);
            Assert.Equal(3, host.Logs.Of<PushHub>().Count(l => l.Level == LogLevel.Information && l.Message.Contains("push connection stopped")));
            Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
        }
        finally
        {
            all.TrySetResult();
        }
    }

    [Fact]
    public async Task A_client_that_does_not_stop_in_time_is_left_behind_with_a_warning_and_can_do_no_harm()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        Func<DepositHint, ValueTask>? say = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first client ignores every word to stop, keeps talking and fails in the end. The ones after it behave.
        factory.OnCreate = (_, _) => factory.Calls > 1
            ? new FakePushClient()
            : new ScriptedClient(async (onHint, _) =>
            {
                say = onHint;
                await release.Task;
                throw new InvalidOperationException("late");
            }) { IsConnected = true };
        host.PushHub.StopPatience = TimeSpan.FromMilliseconds(50);
        try
        {
            var account = await host.AddAccountAsync(Store);
            var key = account.AccountKey;
            var reservation = await host.ReserveAsync(Store, "inv-1");
            await host.PushHub.SyncAsync();
            Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));

            await host.PushHub.SyncAsync().WaitAsync(Patience / 2, TestContext.Current.CancellationToken);

            // Given up on: said so once, and nothing of the client is left with the account.
            var warning = Assert.Single(host.Logs.Of<PushHub>(), l => l.Level >= LogLevel.Warning);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains("did not stop in time", warning.Message);
            Assert.Null(warning.Exception);
            Assert.DoesNotContain(host.Logs.Of<PushHub>(), l => l.Message.Contains("push connection stopped"));
            Assert.Empty(host.PushHub.ActiveKeys);
            Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(key));
            Assert.False(host.PushState.IsConnected(key));
            Assert.Null(host.PushState.LastError(key));

            // The next invoice gets a client of its own, which gives up: the account waits for its next start.
            await host.ReserveAsync(Store, "inv-2");
            await host.PushHub.SyncAsync();
            await FailAsync(host, key, (FakePushClient)factory.Clients.Last(), new HttpRequestException("No route to host"));
            await host.PushHub.SyncAsync();
            var paused = new PushSnapshot(PushPhase.Paused, 1, host.Now + PushHub.RestartPause);
            Assert.Equal(paused, host.PushHub.Snapshot(key));
            Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));
            Assert.Equal(0, await host.WatchAsync());
            var reads = Reads(account);

            // The client that was left behind still talks. That is not the word of a working connection:
            // the pause stands, the problem stays on show and nothing is read because of it.
            Assert.NotNull(say);
            await say(new DepositHint("USDT"));
            Assert.Equal(paused, host.PushHub.Snapshot(key));
            Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));
            Assert.Equal(0, await host.WatchAsync());
            Assert.Equal(reads, Reads(account));

            // It ends at last, with an error. Said in one line, and no problem of the account.
            release.SetResult();
            var deadline = DateTime.UtcNow + Patience;
            while (!host.Logs.Of<PushHub>().Any(l => l.Message.Contains("push connection stopped after all")) && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Single(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Information && l.Message.Contains("push connection stopped after all"));
            Assert.Equal(paused, host.PushHub.Snapshot(key));
            Assert.Equal("The exchange could not be reached.", host.PushState.LastError(key));
            Assert.Equal(2, host.Logs.Of<PushHub>().Count(l => l.Level >= LogLevel.Warning));
            Assert.Single(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Warning && l.Message.Contains("the push connection ended"));

            await host.PushHub.StopAllAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task While_a_new_key_s_client_takes_the_old_one_s_place_the_account_never_looks_unneeded()
    {
        var (host, factory) = await ScriptedHostAsync();
        await using var _ = host;
        factory.OnCreate = (_, _) => new FakePushClient();
        var account = await host.AddAccountAsync(Store, uid: "rekeyed-push-4");
        var key = account.AccountKey;
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        // An invoice waits the whole time and a client runs the whole time, the old key's or the new one's.
        // Two readers ask without a break while the key changes ten times; no answer may be anything else.
        var running = new PushSnapshot(PushPhase.Running, 0, null);
        using var done = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
        {
            var other = new HashSet<PushSnapshot>();
            while (!done.IsCancellationRequested)
            {
                var snapshot = host.PushHub.Snapshot(key);
                if (snapshot != running)
                    other.Add(snapshot);
            }
            return other;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                var newKey = "key-new-" + Guid.NewGuid().ToString("N");
                host.Exchanges.Register(newKey, new FakeExchange { Uid = "rekeyed-push-4" }.Offer("USDT", "tron", "TRX"));
                Assert.True((await host.Accounts.UpdateAsync(Store, account.View.Id, new AccountUpdate { ApiKey = newKey, ApiSecret = "secret-new-0123456789" })).Ok);
                await host.PushHub.SyncAsync();
                Assert.Equal(newKey, factory.Requests.Last().Options.Credentials.ApiKey);
            }
        }
        finally
        {
            done.Cancel();
        }

        Assert.Equal(11, factory.Calls);
        Assert.All(await Task.WhenAll(readers), other => Assert.Empty(other));
        Assert.Equal(10, factory.Clients.Take(10).Count(client => ((FakePushClient)client).Stopped.IsCompleted));
        Assert.False(((FakePushClient)factory.Clients.Last()).Stopped.IsCompleted);

        await host.PushHub.StopAllAsync();
    }

    // ---- No credentials in what is kept or logged ---------------------------------------------------

    [Fact]
    public async Task The_last_error_of_a_client_is_handed_out_without_the_account_s_key()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.View.Id));
        Assert.Equal(account.ApiKey, credentials.ApiKey);
        Assert.NotNull(credentials.Passphrase);

        // The clients of the exchanges hand out a text that is safe already. The state does not count on
        // that: a client is whatever the factory builds, and this one repeats what was sent to the exchange.
        client.IsConnected = false;
        client.LastError = $"login failed for {credentials.ApiKey}\r\nsign={credentials.ApiSecret}\npassphrase={credentials.Passphrase} " +
                           new string('x', 2000);

        var shown = host.PushState.LastError(account.AccountKey);

        Assert.NotNull(shown);
        Assert.StartsWith("login failed for *** sign=*** passphrase=*** xxx", shown);
        Assert.DoesNotContain(credentials.ApiKey, shown);
        Assert.DoesNotContain(credentials.ApiSecret, shown);
        Assert.DoesNotContain(credentials.Passphrase!, shown);
        Assert.DoesNotContain('\n', shown);
        Assert.DoesNotContain('\r', shown);
        Assert.Equal(ErrorText.MaxLength + 3, shown.Length);
        Assert.Equal(ErrorText.Redact(client.LastError, credentials), shown);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task An_empty_error_text_is_no_error()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        client.LastError = "";

        Assert.Null(host.PushState.LastError(account.AccountKey));

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task What_a_client_ended_with_is_kept_and_logged_without_the_account_s_key()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.View.Id));

        // The exchange's own answer repeats the key and the signature input.
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new ExchangeApiException(ExchangeKind.Binance,
            HttpStatusCode.Unauthorized, "-2015", $"Invalid API-key {credentials.ApiKey}, secret {credentials.ApiSecret}, passphrase {credentials.Passphrase}."));

        var kept = host.PushState.LastError(account.AccountKey);
        Assert.Equal("Binance: Invalid API-key ***, secret ***, passphrase ***. (code -2015) [HTTP 401]", kept);
        var warning = Assert.Single(host.Logs.Of<PushHub>(), l => l.Level == LogLevel.Warning);
        Assert.Contains(kept!, warning.Message);
        Assert.DoesNotContain(credentials.ApiKey, host.Logs.Everything);
        Assert.DoesNotContain(credentials.ApiSecret, host.Logs.Everything);
        Assert.DoesNotContain(credentials.Passphrase!, host.Logs.Everything);

        // Any other kind of error may carry anything: only its kind is kept.
        await host.PushHub.SyncAsync();
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(),
            new UriFormatException($"wss://stream.example/ws?listenKey=LISTEN-KEY-0123456789&key={credentials.ApiKey}"));

        Assert.Equal("Unexpected error (UriFormatException).", host.PushState.LastError(account.AccountKey));
        Assert.DoesNotContain("LISTEN-KEY-0123456789", host.Logs.Everything);
        Assert.DoesNotContain(credentials.ApiKey, host.Logs.Everything);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task Nothing_the_hub_logs_holds_a_key_a_secret_or_a_passphrase()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.View.Id));
        await host.PushHub.SyncAsync();
        await host.Push.Created.Last().SendAsync(new DepositHint("USDT"));
        await host.WatchAsync();
        await FailAsync(host, account.AccountKey, host.Push.Created.Last(), new InvalidOperationException(credentials.ApiSecret));
        await host.PushHub.SyncAsync();
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));
        await host.PushHub.SyncAsync();
        await host.PushHub.StopAllAsync();

        Assert.NotEmpty(host.Logs.Of<PushHub>());
        Assert.DoesNotContain(credentials.ApiKey, host.Logs.Everything);
        Assert.DoesNotContain(credentials.ApiSecret, host.Logs.Everything);
        Assert.DoesNotContain(credentials.Passphrase!, host.Logs.Everything);
        Assert.DoesNotContain((await host.AccountRowAsync(account.View.Id)).Credentials, host.Logs.Everything);
    }

    // ---- Polling goes on regardless -----------------------------------------------------------------

    [Fact]
    public async Task While_a_connection_is_down_or_waits_for_its_next_start_the_timer_finds_the_deposit()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(DepositWatcher.PushedInterval, Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);

        // The client gives up: from this moment the store's own pace counts again, before the hub has even looked.
        await FailAsync(host, account.AccountKey, client, new InvalidOperationException("gone"));
        Assert.Equal(TimeSpan.FromSeconds(15), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);
        await host.PushHub.SyncAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);

        host.Advance(TimeSpan.FromSeconds(3));
        account.Exchange.Put(host.Deposit("during-pause-1", 25m));
        host.Advance(TimeSpan.FromSeconds(12));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Equal(25m, host.Payments.Added[0].Amount);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_connection_that_stays_silent_does_not_keep_a_deposit_from_being_found()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(TimeSpan.FromSeconds(10));
        account.Exchange.Put(host.Deposit("silent-1", 25m));

        // Connected, but the exchange never says a word about the deposit.
        host.Advance(DepositWatcher.PushedInterval - TimeSpan.FromSeconds(11));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_message_while_the_exchange_cannot_be_read_does_not_break_the_reading()
    {
        await using var host = await PushingHostAsync();
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(TimeSpan.FromSeconds(2));
        account.Exchange.Put(host.Deposit("after-outage-1", 25m));

        account.Exchange.DepositsError = new HttpRequestException("Connection refused");
        await client.SendAsync(new DepositHint("USDT"));
        await host.WatchAsync();
        Assert.Empty(host.Payments.Added);
        Assert.False(client.Stopped.IsCompleted);

        // The exchange answers again: the watcher's timer brings the deposit in, with or without a message.
        account.Exchange.DepositsError = null;
        host.Advance(DepositWatcher.MaxBackoff);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);

        await host.PushHub.StopAllAsync();
    }

    // ---- Support ------------------------------------------------------------------------------------

    private sealed class ScriptedClient(Func<Func<DepositHint, ValueTask>, CancellationToken, Task> run) : IDepositPushClient
    {
        public bool IsConnected { get; set; }
        public string? LastError { get; set; }
        public Task RunAsync(Func<DepositHint, ValueTask> onHint, CancellationToken cancellationToken) => run(onHint, cancellationToken);
    }

    /// <summary>A factory that records what it was asked for and answers what the test tells it to.</summary>
    private sealed class ScriptedFactory : IPushClientFactory
    {
        private readonly ConcurrentQueue<(ExchangeDescriptor Descriptor, ExchangeConnectionOptions Options)> _requests = new();
        private readonly ConcurrentQueue<IDepositPushClient> _clients = new();
        private int _calls;

        public Func<ExchangeDescriptor, ExchangeConnectionOptions, IDepositPushClient?> OnCreate { get; set; } = (_, _) => null;
        public int Calls => Volatile.Read(ref _calls);
        public List<(ExchangeDescriptor Descriptor, ExchangeConnectionOptions Options)> Requests => _requests.ToList();
        public List<IDepositPushClient> Clients => _clients.ToList();

        public IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options)
        {
            Interlocked.Increment(ref _calls);
            _requests.Enqueue((descriptor, options));
            var client = OnCreate(descriptor, options);
            if (client is not null)
                _clients.Enqueue(client);
            return client;
        }
    }
}
