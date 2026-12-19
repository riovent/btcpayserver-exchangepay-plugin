using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>Exact-amount mode: many invoices per account, told apart by what they are asked to pay.</summary>
public sealed class ExactAmountReservationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    private async Task<TestHost> ExactHostAsync(Action<Configuration.ExchangePayStoreSettings>? more = null)
    {
        var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            more?.Invoke(s);
        });
        return host;
    }

    [Fact]
    public async Task Invoices_of_the_same_amount_on_one_account_are_asked_for_different_amounts()
    {
        await using var host = await ExactHostAsync();
        var account = await host.AddAccountAsync(Store, uid: "100");

        var first = await host.ReserveAsync(Store, "inv-1", amount: 10m);
        var second = await host.ReserveAsync(Store, "inv-2", amount: 10m);
        var third = await host.ReserveAsync(Store, "inv-3", amount: 10m);
        var other = await host.ReserveAsync(Store, "inv-4", amount: 25.5m);

        Assert.All(new[] { first, second, third, other }, r => Assert.Equal(account.Id, r.AccountId));
        Assert.All(new[] { first, second, third, other }, r => Assert.Equal(MatchMode.ExactAmount, r.Mode));
        Assert.Equal([0, 1, 2, 0], new[] { first, second, third, other }.Select(r => r.AmountSlot).ToArray());
        Assert.Equal([10m, 10.01m, 10.02m, 25.5m], new[] { first, second, third, other }.Select(r => r.ExpectedAmount!.Value).ToArray());
        Assert.Equal(first.ExpectedAmount, first.ClaimAmount);
        Assert.Equal("binance:100|USDT|*|10", first.LockKey);
        Assert.Equal("binance:100|USDT|*|10.01", second.LockKey);
        Assert.Equal("binance:100|USDT|*|25.5", other.LockKey);
        // One address for all of them: the amount is what tells the payments apart.
        Assert.Single(new[] { first, second, third, other }.Select(r => r.Address).Distinct());
    }

    [Fact]
    public async Task The_plain_amount_is_used_on_every_account_before_anyone_pays_extra()
    {
        await using var host = await ExactHostAsync();
        var a = await host.AddAccountAsync(Store);
        var b = await host.AddAccountAsync(Store);

        var rows = new List<Data.ReservationData>();
        for (var i = 1; i <= 4; i++)
            rows.Add(await host.ReserveAsync(Store, "inv-" + i, amount: 99.99m));

        Assert.Equal([a.Id, b.Id, a.Id, b.Id], rows.Select(r => r.AccountId).ToArray());
        Assert.Equal([0, 0, 1, 1], rows.Select(r => r.AmountSlot).ToArray());
        Assert.Equal([99.99m, 99.99m, 100m, 100m], rows.Select(r => r.ExpectedAmount!.Value).ToArray());
    }

    [Fact]
    public async Task An_invoice_without_an_amount_cannot_use_the_mode()
    {
        await using var host = await ExactHostAsync();
        var account = await host.AddAccountAsync(Store);

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"));

        Assert.Equal(ReserveOutcome.AmountRequired, result.Outcome);
        Assert.Equal("USDT can't be used for an invoice without a fixed amount.", result.PayerMessage("USDT"));
        Assert.Empty(await host.AllReservationsAsync());
        Assert.Empty(account.Exchange.AddressRequests);
    }

    [Fact]
    public async Task When_every_amount_slot_is_taken_the_account_is_busy()
    {
        await using var host = await ExactHostAsync(s => s.MaxAmountSlots = 2);
        await host.AddAccountAsync(Store);

        await host.ReserveAsync(Store, "inv-1", amount: 10m);
        await host.ReserveAsync(Store, "inv-2", amount: 10m);
        var third = await host.Reservations.ReserveAsync(host.Request(Store, "inv-3", amount: 10m));
        // 10.01 is taken by the second invoice, 10.02 is the next free amount for this one.
        var near = await host.Reservations.ReserveAsync(host.Request(Store, "inv-4", amount: 10.01m));

        Assert.Equal(ReserveOutcome.Busy, third.Outcome);
        Assert.Equal(ReserveOutcome.Reserved, near.Outcome);
        Assert.Equal(1, near.Reservation!.AmountSlot);
        Assert.Equal(10.02m, near.Reservation.ExpectedAmount);
    }

    [Fact]
    public async Task A_released_amount_can_be_asked_for_again()
    {
        await using var host = await ExactHostAsync();
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1", amount: 10m);
        await host.ReserveAsync(Store, "inv-2", amount: 10m);

        await host.Reservations.ReleaseAsync(first.Id);
        var third = await host.ReserveAsync(Store, "inv-3", amount: 10m);

        Assert.Equal(0, third.AmountSlot);
        Assert.Equal(10m, third.ExpectedAmount);
    }

    [Fact]
    public async Task The_same_network_asked_twice_keeps_the_amount()
    {
        await using var host = await ExactHostAsync();
        await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-0", amount: 10m);
        var first = await host.ReserveAsync(Store, "inv-1", amount: 10m);

        var again = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", amount: 10m));

        Assert.Equal(ReserveOutcome.Existing, again.Outcome);
        Assert.Equal(first.Id, again.Reservation!.Id);
        Assert.Equal(10.01m, again.Reservation.ExpectedAmount);
    }

    [Fact]
    public async Task A_renewal_takes_a_new_claim_for_the_amount_still_due()
    {
        await using var host = await ExactHostAsync(s => s.MaxReservationsPerInvoice = 1);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "ethereum").Offer("USDC", "tron"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        var first = await host.ReserveAsync(Store, "inv-1", amount: 10m);

        // What the prompt service does after a partial payment: give the old claim back, take one for the rest.
        await host.Reservations.ReleaseAsync(first.Id);
        var renewed = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", amount: 4m) with { Renewal = true });
        var otherNetwork = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", networkId: "ethereum", amount: 4m));
        var otherAsset = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDC", amount: 4m));

        Assert.Equal(ReserveOutcome.Reserved, renewed.Outcome);
        Assert.NotEqual(first.Id, renewed.Reservation!.Id);
        Assert.Equal(4m, renewed.Reservation.ExpectedAmount);
        // The claim covers the account's other networks too, so showing another one is no new claim.
        Assert.Equal(ReserveOutcome.Switched, otherNetwork.Outcome);
        Assert.Equal(renewed.Reservation.Id, otherNetwork.Reservation!.Id);
        Assert.Equal(4m, otherNetwork.Reservation.ExpectedAmount);
        // The payer's own requests for something new are still held to the limit.
        Assert.Equal(ReserveOutcome.LimitReached, otherAsset.Outcome);
    }

    [Fact]
    public async Task After_two_partial_payments_the_invoice_can_still_take_another_asset()
    {
        await using var host = await ExactHostAsync(s => s.MaxReservationsPerInvoice = 3);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDC", "tron"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        var claim = await host.ReserveAsync(Store, "inv-1", amount: 10m);

        // Two payments that were too small: each time the old claim is given back and one is taken for the rest.
        foreach (var rest in new[] { 6m, 2m })
        {
            await host.Reservations.ReleaseAsync(claim.Id);
            claim = (await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", amount: rest) with { Renewal = true })).Reservation!;
        }
        var otherAsset = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", "USDC", amount: 2m));

        // Three rows by now, one of them held. The limit of 3 is on what the invoice holds.
        Assert.Equal(3, (await host.AllReservationsAsync()).Count(r => r.InvoiceId == "inv-1" && r.PaymentMethodId == claim.PaymentMethodId));
        Assert.Equal(ReserveOutcome.Reserved, otherAsset.Outcome);
    }

    [Fact]
    public async Task With_the_network_lock_the_same_amount_can_be_asked_for_on_two_networks()
    {
        await using var host = await ExactHostAsync(s => s.LockScope = LockScope.Network);
        await host.AddAccountAsync(Store, uid: "200");

        var tron = await host.ReserveAsync(Store, "inv-1", networkId: "tron", amount: 10m);
        var ethereum = await host.ReserveAsync(Store, "inv-2", networkId: "ethereum", amount: 10m);
        var tronAgain = await host.ReserveAsync(Store, "inv-3", networkId: "tron", amount: 10m);

        Assert.Equal("binance:200|USDT|tron|10", tron.LockKey);
        Assert.Equal("binance:200|USDT|ethereum|10", ethereum.LockKey);
        Assert.Equal([0, 0, 1], new[] { tron, ethereum, tronAgain }.Select(r => r.AmountSlot).ToArray());
    }

    [Fact]
    public async Task Claims_of_both_modes_on_one_exchange_account_keep_out_of_each_others_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("exact-store", uid: "shared");
        await host.AddAccountAsync("reserved-store", uid: "shared");
        await host.SaveSettingsAsync("exact-store", s => s.Mode = MatchMode.ExactAmount);

        // An exact claim is in the way of a claim on everything, and the other way round.
        var exact = await host.ReserveAsync("exact-store", "inv-1", amount: 10m);
        var whole = await host.Reservations.ReserveAsync(host.Request("reserved-store", "inv-2"));
        Assert.Equal(ReserveOutcome.Busy, whole.Outcome);

        await host.Reservations.ReleaseAsync(exact.Id);
        await host.ReserveAsync("reserved-store", "inv-2");
        var exactAgain = await host.Reservations.ReserveAsync(host.Request("exact-store", "inv-3", amount: 10m));
        Assert.Equal(ReserveOutcome.Busy, exactAgain.Outcome);
    }

    [Fact]
    public async Task The_stores_tolerance_is_kept_with_the_reservation()
    {
        await using var host = await ExactHostAsync();
        await host.AddAccountAsync(Store);

        var normal = await host.Reservations.ReserveAsync(host.Request(Store, "inv-1", amount: 10m, tolerance: 1.5m));
        var absurd = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", amount: 20m, tolerance: 250m));

        Assert.Equal(1.5m, normal.Reservation!.TolerancePercent);
        Assert.Equal(100m, absurd.Reservation!.TolerancePercent);
    }

    [Fact]
    public async Task Amounts_that_only_differ_in_trailing_zeros_are_the_same_claim()
    {
        await using var host = await ExactHostAsync();
        await host.AddAccountAsync(Store);

        var first = await host.ReserveAsync(Store, "inv-1", amount: 10.50m);
        var second = await host.ReserveAsync(Store, "inv-2", amount: 10.5m);

        Assert.Equal(0, first.AmountSlot);
        Assert.Equal(1, second.AmountSlot);
        Assert.Equal(10.51m, second.ExpectedAmount);
    }
}
