using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>When a claim goes back: cooldown after payment, grace after expiry, the releaser and the start-up check.</summary>
public sealed class ReleaseTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task A_paid_invoice_gives_its_claim_back_after_the_cooldown()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");

        host.Advance(TimeSpan.FromMinutes(1));
        var paidAt = host.Now;
        host.SetStage("inv-1", InvoiceStage.Paid);
        Assert.Equal(1, await host.Reservations.OnInvoicePaidAsync("inv-1"));
        Assert.Equal(paidAt.AddMinutes(2), (await host.Reservations.GetAsync(reservation.Id))!.ReleaseAt);

        // Inside the cooldown the account stays with the invoice: a second transfer of the payer still counts.
        host.Advance(TimeSpan.FromMinutes(2) - Second);
        Assert.Equal(0, await host.Releaser.RunAsync());
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Outcome);

        host.Advance(Second);
        Assert.Equal(1, await host.Releaser.RunAsync());
        var released = (await host.Reservations.GetAsync(reservation.Id))!;
        Assert.False(released.Active);
        Assert.Equal(host.Now, released.ReleasedAt);
        // Kept on record, with the time until which a late payment still belongs to the invoice.
        Assert.Equal(reservation.LateUntil, released.LateUntil);
        Assert.Equal(reservation.Address, released.Address);

        Assert.Equal(ReserveOutcome.Reserved, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Outcome);
    }

    [Fact]
    public async Task The_cooldown_is_the_stores_setting()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.PaidCooldownMinutes = 0);
        await host.ReserveAsync(Store, "inv-1");

        host.SetStage("inv-1", InvoiceStage.Paid);
        await host.Reservations.OnInvoicePaidAsync("inv-1");

        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task An_expired_invoice_keeps_its_claim_for_the_grace_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var invoice = host.OpenInvoice(Store, "inv-1");
        var reservation = await host.ReserveAsync(Store, "inv-1");

        // BTCPay marks the invoice expired a little after its expiry time.
        host.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(20));
        host.SetStage("inv-1", InvoiceStage.Expired);
        // The release was planned from the expiry time when the claim was taken; the event does not push it back.
        Assert.Equal(0, await host.Reservations.OnInvoiceEndedAsync("inv-1"));
        Assert.Equal(invoice.ExpiresAt.AddMinutes(10), (await host.Reservations.GetAsync(reservation.Id))!.ReleaseAt);

        host.Time.Now = invoice.ExpiresAt.AddMinutes(10) - Second;
        Assert.Equal(0, await host.Releaser.RunAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.Releaser.RunAsync());
        Assert.False((await host.Reservations.GetAsync(reservation.Id))!.Active);
    }

    [Fact]
    public async Task An_invoice_marked_invalid_early_gives_its_claim_back_after_the_grace_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.ReleaseGraceMinutes = 4);
        var reservation = await host.ReserveAsync(Store, "inv-1");

        host.Advance(TimeSpan.FromMinutes(1));
        var endedAt = host.Now;
        host.SetStage("inv-1", InvoiceStage.Invalid);
        Assert.Equal(1, await host.Reservations.OnInvoiceEndedAsync("inv-1"));

        Assert.Equal(endedAt.AddMinutes(4), (await host.Reservations.GetAsync(reservation.Id))!.ReleaseAt);
        host.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task A_later_event_never_keeps_an_account_away_for_longer()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromMinutes(1));
        await host.Reservations.OnInvoicePaidAsync("inv-1");
        var planned = (await host.Reservations.GetAsync(reservation.Id))!.ReleaseAt;

        host.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await host.Reservations.OnInvoicePaidAsync("inv-1"));
        Assert.Equal(0, await host.Reservations.OnInvoiceEndedAsync("inv-1"));

        Assert.Equal(planned, (await host.Reservations.GetAsync(reservation.Id))!.ReleaseAt);
    }

    [Fact]
    public async Task Events_for_an_invoice_without_claims_change_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var other = await host.ReserveAsync(Store, "inv-1");

        Assert.Equal(0, await host.Reservations.OnInvoicePaidAsync("unknown"));
        Assert.Equal(0, await host.Reservations.OnInvoiceEndedAsync("unknown"));

        Assert.Equal(other.ReleaseAt, (await host.Reservations.GetAsync(other.Id))!.ReleaseAt);
    }

    [Fact]
    public async Task Every_claim_of_a_paid_invoice_is_given_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDC", "tron"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        await host.ReserveAsync(Store, "inv-1", "USDT");
        await host.ReserveAsync(Store, "inv-1", "USDC");

        host.SetStage("inv-1", InvoiceStage.Paid);
        Assert.Equal(2, await host.Reservations.OnInvoicePaidAsync("inv-1"));
        host.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(2, await host.Releaser.RunAsync());
        Assert.Empty(await host.Reservations.ListActiveAsync(Store));
    }

    [Fact]
    public async Task An_invoice_whose_expiry_was_moved_keeps_its_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var invoice = host.OpenInvoice(Store, "inv-1");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        var movedTo = invoice.ExpiresAt.AddMinutes(45);
        host.Invoices.Set(invoice with { ExpiresAt = movedTo });

        host.Time.Now = reservation.ReleaseAt.AddSeconds(5);
        Assert.Equal(0, await host.Releaser.RunAsync());

        var row = (await host.Reservations.GetAsync(reservation.Id))!;
        Assert.True(row.Active);
        Assert.Equal(movedTo.AddMinutes(10), row.ReleaseAt);

        host.Time.Now = movedTo.AddMinutes(10);
        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task An_open_invoice_past_its_expiry_and_grace_is_released_without_waiting_for_an_event()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");

        host.Time.Now = reservation.ReleaseAt;

        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task The_claim_of_a_deleted_invoice_is_released_when_it_is_due()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        host.Invoices.Remove("inv-1");

        Assert.Equal(0, await host.Releaser.RunAsync());
        host.Time.Now = reservation.ReleaseAt;
        Assert.Equal(1, await host.Releaser.RunAsync());
    }

    [Fact]
    public async Task The_releasers_periodic_run_survives_a_failing_lookup()
    {
        FaultyInvoiceLookup? lookup = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var inner = (IInvoiceLookup)services.Last(d => d.ServiceType == typeof(IInvoiceLookup)).ImplementationInstance!;
            services.AddSingleton<IInvoiceLookup>(lookup = new FaultyInvoiceLookup(inner));
        });
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        host.SetStage("inv-1", InvoiceStage.Expired);
        host.Time.Now = reservation.ReleaseAt;
        lookup!.Down = true;

        // The scheduled entry point: nothing thrown, whatever happens inside.
        await host.Releaser.Do(CancellationToken.None);

        // The lookup was asked and failed, together and for the one invoice alone.
        Assert.Equal(2, lookup.Calls);
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>());
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains(FaultyInvoiceLookup.DownError, error.Exception);
        // What became of the invoice is not known, so the claim stays.
        var kept = (await host.Reservations.GetAsync(reservation.Id))!;
        Assert.Equal((true, reservation.ReleaseAt), (kept.Active, kept.ReleaseAt));

        lookup.Down = false;
        await host.Releaser.Do(CancellationToken.None);

        Assert.False((await host.Reservations.GetAsync(reservation.Id))!.Active);
    }

    [Fact]
    public async Task A_reservation_that_never_got_an_address_is_removed_not_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // What a crash between claiming and completing leaves behind.
        await using (var db = database.CreateContext())
        {
            db.Reservations.Add(new ReservationData
            {
                Id = "half-done",
                StoreId = Store,
                InvoiceId = "inv-crashed",
                PaymentMethodId = "USDT-EXCHANGEPAY",
                AccountId = account.Id,
                AccountKey = account.AccountKey,
                Asset = "USDT",
                NetworkId = "tron",
                Chain = "TRX",
                Address = null,
                Mode = MatchMode.ReservedAddress,
                Scope = LockScope.Asset,
                BucketKey = account.AccountKey + "|USDT",
                LockKey = account.AccountKey + "|USDT|*|*",
                Active = true,
                From = host.Now,
                ReleaseAt = host.Now.AddMinutes(25),
                LateUntil = host.Now.AddHours(24),
                CreatedAt = host.Now
            });
            await db.SaveChangesAsync();
        }

        // It holds the account, but nothing is read or credited for it.
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Outcome);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());

        host.Advance(TimeSpan.FromMinutes(25));
        Assert.Equal(1, await host.Releaser.RunAsync());
        Assert.Empty(await host.AllReservationsAsync());
        Assert.Equal(ReserveOutcome.Reserved, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Outcome);
    }

    // ---- Start-up reconciliation -----------------------------------------------------------------

    [Fact]
    public async Task At_start_up_claims_are_brought_in_line_with_what_happened_to_their_invoices()
    {
        await using var host = await TestHost.CreateAsync(database);
        for (var i = 0; i < 5; i++)
            await host.AddAccountAsync(Store);
        var open = await host.ReserveAsync(Store, "inv-open");
        var paid = await host.ReserveAsync(Store, "inv-paid");
        var settled = await host.ReserveAsync(Store, "inv-settled");
        var expired = await host.ReserveAsync(Store, "inv-expired");
        var gone = await host.ReserveAsync(Store, "inv-gone");

        // The server was down while all of this happened.
        host.Advance(TimeSpan.FromMinutes(1));
        host.SetStage("inv-paid", InvoiceStage.Paid);
        host.SetStage("inv-settled", InvoiceStage.Settled);
        host.SetStage("inv-expired", InvoiceStage.Expired);
        host.Invoices.Remove("inv-gone");
        var restart = host.Fork();
        var now = host.Now;

        var changed = await restart.Reconciler.RunAsync();

        Assert.Equal(4, changed);
        async Task<ReservationData> Row(ReservationData r) => (await host.Reservations.GetAsync(r.Id))!;
        Assert.Equal(open.ReleaseAt, (await Row(open)).ReleaseAt);
        Assert.Equal(now.AddMinutes(2), (await Row(paid)).ReleaseAt);
        Assert.Equal(now.AddMinutes(2), (await Row(settled)).ReleaseAt);
        Assert.Equal(now.AddMinutes(10), (await Row(expired)).ReleaseAt);
        Assert.All(new[] { await Row(open), await Row(paid), await Row(settled), await Row(expired) }, r => Assert.True(r.Active));
        // Nothing can be credited to an invoice that no longer exists.
        var released = await Row(gone);
        Assert.False(released.Active);
        Assert.Equal(now, released.ReleasedAt);

        // Running it again changes nothing.
        Assert.Equal(0, await restart.Reconciler.RunAsync());
    }

    [Fact]
    public async Task At_start_up_claims_that_are_overdue_are_given_back_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromHours(3));
        host.SetStage("inv-1", InvoiceStage.Expired);

        await host.Fork().Reconciler.RunAsync();

        var row = (await host.Reservations.GetAsync(reservation.Id))!;
        Assert.False(row.Active);
        Assert.Equal(host.Now, row.ReleasedAt);
    }

    [Fact]
    public async Task The_start_up_check_on_an_empty_database_does_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);

        Assert.Equal(0, await host.Reconciler.RunAsync());
        Assert.Equal(0, await host.Releaser.RunAsync());
    }
}
