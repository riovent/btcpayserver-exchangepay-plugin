using System.Net;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>Reserved-address mode, the default: one invoice per account at a time.</summary>
public sealed class ReservationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    [Fact]
    public async Task Reserving_sets_the_account_aside_and_returns_its_address()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "100");
        var invoice = host.OpenInvoice(Store, "inv-1");
        var now = host.Now;

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.True(result.Ok);
        Assert.Equal(account.Id, result.Account!.Id);
        Assert.Equal("TRX", result.Network!.Chain);
        var row = result.Reservation!;
        Assert.True(row.Active);
        Assert.Equal(Store, row.StoreId);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal("USDT-EXCHANGEPAY", row.PaymentMethodId);
        Assert.Equal(account.Id, row.AccountId);
        Assert.Equal("binance:100", row.AccountKey);
        Assert.Equal("USDT", row.Asset);
        Assert.Equal("tron", row.NetworkId);
        Assert.Equal("TRX", row.Chain);
        Assert.Equal("addr-100-usdt-trx", row.Address);
        Assert.Null(row.Memo);
        Assert.Equal(MatchMode.ReservedAddress, row.Mode);
        Assert.Equal(LockScope.Asset, row.Scope);
        Assert.Null(row.ClaimNetworkId);
        Assert.Null(row.ClaimAmount);
        Assert.Null(row.ExpectedAmount);
        Assert.Equal(0, row.AmountSlot);
        Assert.Equal("binance:100|USDT", row.BucketKey);
        Assert.Equal("binance:100|USDT|*|*", row.LockKey);
        Assert.Equal(now, row.CreatedAt);
        // The claim is planned to go back when the invoice has expired and the grace time is over.
        Assert.Equal(invoice.ExpiresAt.AddMinutes(10), row.ReleaseAt);
        Assert.Equal(invoice.MonitoringUntil, row.LateUntil);
        Assert.Null(row.ReleasedAt);

        Assert.Equal(row.From, (await host.Accounts.GetAsync(Store, account.Id))!.LastUsedAt);
        Assert.Equal([row.Id], (await host.Reservations.ListActiveAsync(Store)).Select(r => r.Id).ToArray());
        Assert.Equal(row.Id, (await host.Reservations.GetAsync(row.Id))!.Id);
    }

    [Fact]
    public async Task Invoices_take_the_accounts_in_the_merchants_order_until_all_are_busy()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store);
        var second = await host.AddAccountAsync(Store);

        var one = await host.ReserveAsync(Store, "inv-1");
        var two = await host.ReserveAsync(Store, "inv-2");
        var three = await host.Reservations.ReserveAsync(host.Request(Store, "inv-3"));

        Assert.Equal(first.Id, one.AccountId);
        Assert.Equal(second.Id, two.AccountId);
        Assert.Equal(ReserveOutcome.Busy, three.Outcome);
        Assert.False(three.Ok);
        Assert.Contains("All accounts are busy for USDT", three.PayerMessage("USDT"));
        Assert.Equal(2, (await host.AllReservationsAsync()).Count);
        // The payer reads a sentence and leaves. The log is where the store's owner learns that a sale
        // found no free account, once for each payer who was turned away and not for the others.
        var line = Assert.Single(host.Logs.Of<ReservationService>(), l => l.Message.Contains("no account is free", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal("Invoice inv-3: no account is free for USDT on tron: 2 account(s) offer it and 2 claim(s) of other invoices hold them; the payer is asked to try again",
            line.Message);
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-4"))).Outcome);
        Assert.Equal(["inv-3", "inv-4"], host.Logs.Of<ReservationService>()
            .Where(l => l.Message.Contains("no account is free", StringComparison.Ordinal)).Select(l => l.Arguments[0]));
    }

    [Fact]
    public async Task Asking_for_the_same_network_twice_returns_the_same_reservation()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        var first = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));
        host.Advance(TimeSpan.FromSeconds(5));
        var second = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.Reserved, first.Outcome);
        Assert.Equal(ReserveOutcome.Existing, second.Outcome);
        Assert.Equal(first.Reservation!.Id, second.Reservation!.Id);
        Assert.Equal(first.Reservation.Address, second.Reservation.Address);
        Assert.Equal(first.Reservation.From, second.Reservation.From);
        Assert.Equal(account.Id, second.Account!.Id);
        Assert.Equal("tron", second.Network!.NetworkId);
        Assert.Single(await host.AllReservationsAsync());
        Assert.Single(account.Exchange.AddressRequests);
        Assert.Single(account.Exchange.DepositQueries);
    }

    [Fact]
    public async Task Changing_the_network_under_the_default_lock_keeps_the_reservation()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "200");
        await host.SaveSettingsAsync(Store, s => s.MaxReservationsPerInvoice = 1);
        var original = await host.ReserveAsync(Store, "inv-1");

        var switched = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum"));

        Assert.Equal(ReserveOutcome.Switched, switched.Outcome);
        var row = switched.Reservation!;
        Assert.Equal(original.Id, row.Id);
        Assert.Equal("ethereum", row.NetworkId);
        Assert.Equal("ETH", row.Chain);
        Assert.Equal("addr-200-usdt-eth", row.Address);
        Assert.Equal(original.From, row.From);
        Assert.Equal(original.LockKey, row.LockKey);
        Assert.Equal(account.Id, switched.Account!.Id);
        Assert.Equal("ETH", switched.Network!.Chain);

        // Going back and forth costs nothing: it is still the one claim, and the limit of one is respected.
        for (var i = 0; i < 4; i++)
        {
            var network = i % 2 == 0 ? "tron" : "ethereum";
            var again = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: network));
            Assert.Equal(ReserveOutcome.Switched, again.Outcome);
            Assert.Equal(original.Id, again.Reservation!.Id);
            Assert.Equal(network, again.Reservation.NetworkId);
        }
        Assert.Single(await host.AllReservationsAsync());
    }

    [Fact]
    public async Task Under_the_network_lock_two_invoices_share_an_account_on_different_networks()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "300");
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var ethereum = await host.ReserveAsync(Store, "inv-2", networkId: "ethereum");
        var tronAgain = await host.Reservations.ReserveAsync(host.Request(Store, "inv-3", networkId: "tron"));

        Assert.Equal(account.Id, tron.AccountId);
        Assert.Equal(account.Id, ethereum.AccountId);
        Assert.Equal(LockScope.Network, tron.Scope);
        Assert.Equal("tron", tron.ClaimNetworkId);
        Assert.Equal("binance:300|USDT|tron|*", tron.LockKey);
        Assert.Equal("binance:300|USDT|ethereum|*", ethereum.LockKey);
        Assert.Equal(tron.BucketKey, ethereum.BucketKey);
        Assert.Equal(ReserveOutcome.Busy, tronAgain.Outcome);

        // The first invoice cannot move to the network the second one holds; it keeps what it has.
        var move = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum"));
        Assert.Equal(ReserveOutcome.Busy, move.Outcome);
        Assert.True((await host.Reservations.GetAsync(tron.Id))!.Active);
    }

    [Fact]
    public async Task Under_the_network_lock_a_network_change_takes_a_second_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var ethereum = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum"));

        Assert.Equal(ReserveOutcome.Reserved, ethereum.Outcome);
        Assert.NotEqual(tron.Id, ethereum.Reservation!.Id);
        // Both addresses were shown to the payer, so both stay watched.
        Assert.Equal(2, (await host.Reservations.ListForInvoiceAsync("inv-1")).Count(r => r.Active));
        Assert.Equal(ReserveOutcome.Existing, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "tron"))).Outcome);
    }

    [Fact]
    public async Task The_network_lock_falls_back_to_the_asset_where_deposits_do_not_always_name_their_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, "kraken", uid: "400");
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron");
        var ethereum = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", networkId: "ethereum"));

        Assert.Equal(LockScope.Asset, tron.Scope);
        Assert.Null(tron.ClaimNetworkId);
        Assert.Equal("kraken:400|USDT|*|*", tron.LockKey);
        Assert.Equal(ReserveOutcome.Busy, ethereum.Outcome);
    }

    [Fact]
    public async Task With_the_rotating_order_the_account_idle_the_longest_comes_next()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store);
        var b = await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.SlotOrder = SlotOrder.Rotate);

        var used = new List<string>();
        for (var i = 1; i <= 4; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + i);
            used.Add(reservation.AccountId);
            await host.Reservations.ReleaseAsync(reservation.Id);
            host.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.Equal([a.Id, b.Id, a.Id, b.Id], used);
    }

    [Fact]
    public async Task With_the_priority_order_the_first_account_is_used_whenever_it_is_free()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store);

        var used = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + i);
            used.Add(reservation.AccountId);
            await host.Reservations.ReleaseAsync(reservation.Id);
            host.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.Equal([a.Id, a.Id, a.Id], used);
    }

    [Fact]
    public async Task The_merchants_order_can_be_changed()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var b = await host.AddAccountAsync(Store);
        await host.Accounts.ReorderAsync(Store, [b.Id]);

        Assert.Equal(b.Id, (await host.ReserveAsync(Store, "inv-1")).AccountId);
    }

    [Fact]
    public async Task An_invoice_cannot_take_more_claims_than_the_store_allows()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDC", "tron").Offer("DAI", "ethereum"));
        await host.SaveSettingsAsync(Store, s => s.MaxReservationsPerInvoice = 2);
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC", "DAI");

        var usdt = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDT", "tron"));
        var usdc = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDC", "tron"));
        var dai = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "DAI", "ethereum"));

        Assert.Equal(ReserveOutcome.Reserved, usdt.Outcome);
        Assert.Equal(ReserveOutcome.Reserved, usdc.Outcome);
        Assert.Equal(ReserveOutcome.LimitReached, dai.Outcome);
        Assert.Contains("can't take another asset or network any more", dai.PayerMessage("DAI"));
        // What it already has can still be asked for.
        Assert.Equal(ReserveOutcome.Existing, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDT", "tron"))).Outcome);
        // The limit is the invoice's own: another invoice still gets the asset this one was refused.
        Assert.Equal(ReserveOutcome.Reserved, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", "DAI", "ethereum"))).Outcome);
    }

    [Fact]
    public async Task Claims_that_were_given_back_do_not_count_against_the_invoices_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.MaxReservationsPerInvoice = 2);

        // The setting is "Accounts one invoice may hold": a claim that was given back holds nothing.
        for (var i = 0; i < 2; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-1");
            await host.Reservations.ReleaseAsync(reservation.Id);
        }
        var third = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.Reserved, third.Outcome);
        Assert.Equal(3, (await host.AllReservationsAsync()).Count(r => r.InvoiceId == "inv-1"));
        Assert.Single(await host.AllReservationsAsync(), r => r.InvoiceId == "inv-1" && r.Active);
    }

    [Fact]
    public async Task The_network_cannot_change_once_a_payment_arrived_on_the_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("dep-1", 4m));
        await host.WatchAsync();
        Assert.Single(host.Payments.Added);

        var change = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum"));
        var same = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "tron"));

        Assert.Equal(ReserveOutcome.PaymentReceived, change.Outcome);
        Assert.Contains("already received", change.PayerMessage("USDT"));
        Assert.Equal(ReserveOutcome.Existing, same.Outcome);
    }

    [Fact]
    public async Task A_network_no_account_offers_is_unavailable()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "bsc", depositEnabled: false));

        var unknown = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "solana"));
        var switchedOff = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "bsc"));
        var otherAsset = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDC", "tron"));
        var noAccounts = await host.Reservations.ReserveAsync(host.Request("empty-store", "inv-9"));

        Assert.All(new[] { unknown, switchedOff, otherAsset, noAccounts }, r => Assert.Equal(ReserveOutcome.NetworkUnavailable, r.Outcome));
        Assert.Contains("not available for USDT right now", unknown.PayerMessage("USDT"));
        Assert.Empty(await host.AllReservationsAsync());
        Assert.Empty(account.Exchange.AddressRequests);
    }

    [Fact]
    public async Task The_assets_configuration_limits_the_networks()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var onlyEthereum = new ExchangePayAssetConfig { Networks = ["ethereum"] };

        var tron = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "tron", config: onlyEthereum));
        var ethereum = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum", config: onlyEthereum));

        Assert.Equal(ReserveOutcome.NetworkUnavailable, tron.Outcome);
        Assert.Equal(ReserveOutcome.Reserved, ethereum.Outcome);
        Assert.Equal([("USDT", "ETH")], account.Exchange.AddressRequests.ToArray());
    }

    [Fact]
    public async Task Only_enabled_receiving_accounts_with_a_working_key_are_offered()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, enabled: false);
        await host.AddAccountAsync(Store, role: AccountRole.Main);
        var rejected = await host.AddAccountAsync(Store);
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == rejected.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.AuthFailedAt, host.Now));

        var nothing = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));
        var usable = await host.AddAccountAsync(Store);
        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.NetworkUnavailable, nothing.Outcome);
        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.Equal(usable.Id, result.Reservation!.AccountId);
    }

    [Fact]
    public async Task The_claim_on_an_exchange_account_holds_across_stores()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("store-1", uid: "shared");
        await host.AddAccountAsync("store-2", uid: "shared");

        var first = await host.ReserveAsync("store-1", "inv-1");
        var second = await host.Reservations.ReserveAsync(host.Request("store-2", "inv-2"));
        await host.Reservations.ReleaseAsync(first.Id);
        var afterRelease = await host.Reservations.ReserveAsync(host.Request("store-2", "inv-2"));

        Assert.Equal(ReserveOutcome.Busy, second.Outcome);
        Assert.Equal(ReserveOutcome.Reserved, afterRelease.Outcome);
        Assert.Equal("store-2", afterRelease.Reservation!.StoreId);
        Assert.Equal(first.LockKey, afterRelease.Reservation.LockKey);
    }

    [Fact]
    public async Task A_memo_from_the_exchange_is_part_of_the_reservation()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e =>
        {
            e.Offer("TON", "ton", "TON", memoRequired: true);
            e.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Chain = chain, NetworkId = "ton", Address = " UQ-shared-address ", Memo = " 778899 " };
        });

        var reservation = await host.ReserveAsync(Store, "inv-1", "TON", "ton");

        Assert.Equal("UQ-shared-address", reservation.Address);
        Assert.Equal("778899", reservation.Memo);
    }

    // ---- Candidate fallback ----------------------------------------------------------------------

    [Fact]
    public async Task When_the_address_request_fails_the_next_account_is_used()
    {
        await using var host = await TestHost.CreateAsync(database);
        var broken = await host.AddAccountAsync(Store);
        var working = await host.AddAccountAsync(Store);
        broken.Exchange.AddressError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.BadGateway, null, "Deposits are suspended.");

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.Equal(working.Id, result.Reservation!.AccountId);
        // The claim on the failing account went back, and the failure is noted on the account.
        Assert.Equal([working.Id], (await host.AllReservationsAsync()).Select(r => r.AccountId).ToArray());
        var view = await host.Accounts.GetAsync(Store, broken.Id);
        Assert.Contains("Deposits are suspended.", view!.LastError);
        Assert.Null(view.AuthFailedAt);

        // The next invoice tries the failing account again, then finds the other one taken.
        var next = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"));
        Assert.Equal(ReserveOutcome.Busy, next.Outcome);
        Assert.Single(await host.AllReservationsAsync());
        Assert.Equal(2, broken.Exchange.AddressRequests.Count);
    }

    [Fact]
    public async Task When_the_baseline_read_fails_the_next_account_is_used()
    {
        await using var host = await TestHost.CreateAsync(database);
        var broken = await host.AddAccountAsync(Store);
        var working = await host.AddAccountAsync(Store);
        broken.Exchange.DepositsError = new HttpRequestException("timeout");

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(working.Id, result.Reservation!.AccountId);
        Assert.Single(await host.AllReservationsAsync());
        Assert.Equal("The exchange could not be reached.", (await host.Accounts.GetAsync(Store, broken.Id))!.LastError);
    }

    [Fact]
    public async Task An_unusable_address_counts_as_a_failure()
    {
        await using var host = await TestHost.CreateAsync(database);
        var broken = await host.AddAccountAsync(Store);
        var working = await host.AddAccountAsync(Store);
        broken.Exchange.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Chain = chain, NetworkId = "tron", Address = "T123\nrm -rf" };

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(working.Id, result.Reservation!.AccountId);
        Assert.Contains("unusable deposit address", (await host.Accounts.GetAsync(Store, broken.Id))!.LastError);
        await using var db = database.CreateContext();
        Assert.Equal(0, await db.AddressCache.CountAsync(a => a.AccountId == broken.Id));
    }

    [Fact]
    public async Task When_every_account_fails_nothing_stays_reserved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store);
        var b = await host.AddAccountAsync(Store);
        a.Exchange.AddressError = new HttpRequestException("down");
        b.Exchange.AddressError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.Busy, result.Outcome);
        Assert.Empty(await host.AllReservationsAsync());
        // A rejected key takes the account out of the offer until it is saved again.
        Assert.NotNull((await host.Accounts.GetAsync(Store, b.Id))!.AuthFailedAt);
        Assert.Null((await host.Accounts.GetAsync(Store, a.Id))!.AuthFailedAt);
    }

    // ---- Baseline --------------------------------------------------------------------------------

    [Fact]
    public async Task The_baseline_read_covers_the_last_half_hour_of_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var now = host.Now;

        var reservation = await host.ReserveAsync(Store, "inv-1");

        var query = Assert.Single(account.Exchange.DepositQueries);
        Assert.Equal(now - ReservationService.BaselineWindow, query.From);
        Assert.Equal(now, query.To);
        Assert.Equal(["USDT"], query.Assets!.ToArray());
        // Strictly after the read: what the read saw can never count for this invoice.
        Assert.Equal(now.AddMilliseconds(1), reservation.From);
        Assert.Equal(now, host.Reader.LastRead(account.AccountKey, "usdt"));
        Assert.Equal(now, (await host.Accounts.GetAsync(Store, account.Id))!.LastReadAt);
    }

    [Fact]
    public async Task A_deposit_that_was_already_there_is_not_taken_for_the_invoices_payment()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.Put(host.Deposit("stranger", 50m, timestamp: host.Now.AddMinutes(-3)));

        var reservation = await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(20));
        await host.WatchAsync();

        var stranger = await host.DepositAsync("stranger");
        Assert.Null(stranger.InvoiceId);
        Assert.Equal(TestHost.Start, stranger.FirstSeen);
        Assert.True(stranger.FirstSeen < reservation.From);
        Assert.Empty(host.Payments.Added);

        // What comes after the reservation began is the invoice's.
        account.Exchange.Put(host.Deposit("payment", 50m));
        host.Advance(TimeSpan.FromSeconds(20));
        await host.WatchAsync();
        Assert.Equal("inv-1", (await host.DepositAsync("payment")).InvoiceId);
        Assert.Null((await host.DepositAsync("stranger")).InvoiceId);
    }

    [Fact]
    public async Task A_deposit_still_on_its_way_before_the_reservation_is_caught_by_the_baseline_even_when_reported_late()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // Read by the baseline while pending; the exchange later settles it with a newer time.
        account.Exchange.Put(host.Deposit("slow", 7m, state: DepositState.Pending, timestamp: host.Now.AddSeconds(-30)));
        await host.ReserveAsync(Store, "inv-1");

        host.Advance(TimeSpan.FromSeconds(20));
        account.Exchange.Put(host.Deposit("slow", 7m, state: DepositState.Settled, timestamp: host.Now));
        await host.WatchAsync();

        var slow = await host.DepositAsync("slow");
        Assert.Equal(DepositState.Settled, slow.State);
        Assert.Null(slow.InvoiceId);
        Assert.Empty(host.Payments.Added);
    }

    [Fact]
    public async Task The_baseline_read_is_skipped_when_the_account_was_read_a_moment_ago()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(first.Id);

        host.Advance(TimeSpan.FromSeconds(30));
        var second = await host.ReserveAsync(Store, "inv-2");
        Assert.Single(account.Exchange.DepositQueries);
        Assert.Equal(host.Now, second.From);
        await host.Reservations.ReleaseAsync(second.Id);

        host.Advance(TimeSpan.FromSeconds(31));
        var third = await host.ReserveAsync(Store, "inv-3");
        Assert.Equal(2, account.Exchange.DepositQueries.Count);
        Assert.Equal(host.Now.AddMilliseconds(1), third.From);
    }

    [Fact]
    public async Task Another_server_process_reads_its_own_baseline()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(first.Id);
        var other = host.Fork();

        host.Advance(TimeSpan.FromSeconds(5));
        var result = await other.Reservations.ReserveAsync(host.Request(Store, "inv-2"));

        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.Equal(2, account.Exchange.DepositQueries.Count);
    }

    [Fact]
    public async Task A_read_of_another_asset_does_not_stand_in_for_the_baseline()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDC", "tron"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");

        await host.ReserveAsync(Store, "inv-1", "USDT");
        await host.ReserveAsync(Store, "inv-1", "USDC");

        Assert.Equal([["USDT"], ["USDC"]], account.Exchange.DepositQueries.Select(q => q.Assets!.ToArray()).ToArray());
    }

    // ---- Address cache ---------------------------------------------------------------------------

    [Fact]
    public async Task An_address_is_asked_from_the_exchange_once_while_it_is_fresh()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "500");
        var row = await host.AccountRowAsync(account.Id);

        var first = await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");
        host.Advance(AddressCacheService.Freshness - TimeSpan.FromSeconds(1));
        var cached = await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");

        Assert.Equal("addr-500-usdt-trx", first.Address);
        Assert.Equal(first, cached);
        Assert.Single(account.Exchange.AddressRequests);

        // The exchange may have rotated the address in the meantime: after the freshness time it is asked again.
        account.Exchange.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Chain = chain, NetworkId = "tron", Address = "rotated-address", Memo = "42" };
        host.Advance(TimeSpan.FromSeconds(1));
        var renewed = await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");

        Assert.Equal("rotated-address", renewed.Address);
        Assert.Equal("42", renewed.Memo);
        Assert.Equal(2, account.Exchange.AddressRequests.Count);
        await using var db = database.CreateContext();
        var stored = await db.AddressCache.AsNoTracking().SingleAsync();
        Assert.Equal((account.Id, "USDT", "TRX", "tron", "rotated-address", "42", host.Now),
            (stored.AccountId, stored.Asset, stored.Chain, stored.NetworkId, stored.Address, stored.Memo, stored.FetchedAt));
    }

    [Fact]
    public async Task Each_network_has_its_own_cached_address_and_the_cache_can_be_emptied()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var row = await host.AccountRowAsync(account.Id);

        var tron = await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");
        var ethereum = await host.Addresses.GetAsync(row, "USDT", "ETH", "ethereum");
        await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");
        Assert.NotEqual(tron.Address, ethereum.Address);
        Assert.Equal(2, account.Exchange.AddressRequests.Count);

        await host.Addresses.InvalidateAsync(account.Id);
        await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");
        Assert.Equal(3, account.Exchange.AddressRequests.Count);
    }

    [Fact]
    public async Task Reservations_reuse_the_cached_address()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        for (var i = 1; i <= 3; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + i);
            await host.Reservations.ReleaseAsync(reservation.Id);
            host.Advance(TimeSpan.FromMinutes(10));
        }

        Assert.Single(account.Exchange.AddressRequests);
    }

    [Fact]
    public async Task A_cached_address_from_the_future_is_not_trusted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var row = await host.AccountRowAsync(account.Id);
        await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");

        // The server's clock was set back.
        host.Advance(TimeSpan.FromHours(-2));
        await host.Addresses.GetAsync(row, "USDT", "TRX", "tron");

        Assert.Equal(2, account.Exchange.AddressRequests.Count);
    }
}
