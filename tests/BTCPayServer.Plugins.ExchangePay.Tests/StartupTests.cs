using System.Diagnostics;
using System.Reflection;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Plugins.GlobalSearch;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using BTCPayServer.Services.Reporting;
using BTCPayServer.Services.Stores;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using ExchangePay.Core.Tests;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using ExchangePayDbContext = BTCPayServer.Plugins.ExchangePay.Data.ExchangePayDbContext;
using ReservationData = BTCPayServer.Plugins.ExchangePay.Data.ReservationData;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the plugin does when the server starts and what runs in the background afterwards: the report in
/// the log, the check of the claims against their invoices, the listener for invoice events, the releaser,
/// the loops of the background services, and the registration that puts all of it into the server.
/// </summary>
public sealed class StartupTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";
    private const string ReconcileFailed = "ExchangePay: reservations could not be checked against their invoices at start-up";
    private const string ReleaseFailed = "Releasing due reservations failed; it is tried again shortly";
    private const string DatabaseDown = "The database is not reachable.";
    private const string GaveUpByItself = "The call took too long and was given up.";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly ExchangePayDefaultRules.Plan NoRules = new([], [], []);

    private static readonly string[] PaidEvents =
    [
        InvoiceEvent.PaidInFull, InvoiceEvent.PaidAfterExpiration, InvoiceEvent.Confirmed, InvoiceEvent.Completed,
        InvoiceEvent.MarkedCompleted
    ];

    private static readonly string[] EndedEvents =
    [
        InvoiceEvent.Expired, InvoiceEvent.ExpiredPaidPartial, InvoiceEvent.MarkedInvalid, InvoiceEvent.FailedToConfirm
    ];

    /// <summary>The events that change nothing for a claim.</summary>
    private static readonly string[] OtherEvents = [InvoiceEvent.Created, InvoiceEvent.PaymentSettled, InvoiceEvent.Refund];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// What a call throws that gave up by itself, a time-out inside a client for one: the exception of a
    /// cancellation, although nobody told the server to stop.
    /// </summary>
    private static TaskCanceledException GaveUp() => new(GaveUpByItself);

    private static async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(watch.Elapsed < Patience, $"Waited too long until {what}.");
            await Task.Delay(25, Cancel);
        }
    }

    private static Task UntilAsync(Func<bool> done, string what) => UntilAsync(() => Task.FromResult(done()), what);

    /// <summary>A background service that is stopped when the test is over, whatever the test's outcome.</summary>
    private sealed class Running(IHostedService service) : IAsyncDisposable
    {
        public static async Task<Running> StartAsync(IHostedService service)
        {
            await service.StartAsync(CancellationToken.None);
            return new Running(service);
        }

        public async ValueTask DisposeAsync() => await service.StopAsync(CancellationToken.None);
    }

    // ---- The report in the log ----------------------------------------------------------------------

    private static IReadOnlyList<LogLine> Report(ExchangePayAssets assets, ExchangePayDefaultRules.Plan? rates = null, PayoutSupport? payouts = null)
    {
        var logs = new CapturedLogs();
        var task = new StartupReport(assets, rates ?? NoRules, payouts ?? new PayoutSupport(null), logs.For<StartupReport>());
        Assert.True(task.ExecuteAsync(CancellationToken.None).IsCompletedSuccessfully);
        return logs.Lines;
    }

    [Fact]
    public void The_report_says_how_many_assets_can_be_paid_with()
    {
        var assets = ExchangePayAssets.FromConfiguration(null);

        var line = Assert.Single(Report(assets));

        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal(typeof(StartupReport).FullName, line.Category);
        Assert.True(assets.All.Count > 10);
        Assert.Equal($"ExchangePay: {assets.All.Count} asset(s) available as payment methods", line.Message);
    }

    [Fact]
    public void An_asset_setting_that_cannot_be_read_is_reported_and_the_built_in_assets_stay()
    {
        var builtIn = ExchangePayAssets.FromConfiguration(null).All.Count;
        var assets = ExchangePayAssets.FromConfiguration("ARKM,X");
        Assert.NotNull(assets.ConfigurationError);

        var lines = Report(assets);

        Assert.Equal(2, lines.Count);
        Assert.Equal(LogLevel.Warning, lines[0].Level);
        Assert.StartsWith("ExchangePay: The setting 'exchangepay-assets' was ignored: ", lines[0].Message);
        Assert.Equal("ExchangePay: " + assets.ConfigurationError, lines[0].Message);
        // Nothing of the setting was taken, not even the part that could be read.
        Assert.Equal((LogLevel.Information, $"ExchangePay: {builtIn} asset(s) available as payment methods"), (lines[1].Level, lines[1].Message));
    }

    [Fact]
    public void An_asset_BTCPay_Server_would_price_as_a_national_currency_is_reported()
    {
        var all = ExchangePayAssets.FromConfiguration(null).All.Count;
        var assets = ExchangePayAssets.FromConfiguration(null, ExchangePayAssets.ReadFiatCodes());

        var lines = Report(assets);

        Assert.Equal(2, lines.Count);
        Assert.Equal(LogLevel.Warning, lines[0].Level);
        Assert.Equal(
            "ExchangePay: MNT can't be offered: BTCPay Server uses the code for a national currency and would price the asset as that currency.",
            lines[0].Message);
        // The asset that is not offered is not counted either.
        Assert.Equal($"ExchangePay: {all - 1} asset(s) available as payment methods", lines[1].Message);
    }

    [Fact]
    public void Assets_that_got_no_default_rate_rule_are_reported_with_what_to_do_about_it()
    {
        var lines = Report(ExchangePayAssets.FromConfiguration(null), new ExchangePayDefaultRules.Plan([], [], ["ABC", "DEF"]));

        Assert.Equal(2, lines.Count);
        Assert.Equal(LogLevel.Warning, lines[0].Level);
        Assert.Equal(
            "ExchangePay: no default rate rule could be added for ABC, DEF. Set a rate rule for them in the store's rate settings.",
            lines[0].Message);
    }

    [Fact]
    public void Everything_that_was_decided_while_registering_is_reported_once()
    {
        var assets = ExchangePayAssets.FromConfiguration("ARKM,X", ExchangePayAssets.ReadFiatCodes());

        var lines = Report(assets, new ExchangePayDefaultRules.Plan([], [], ["ABC"]));

        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Warning, LogLevel.Information], lines.Select(l => l.Level));
        Assert.All(lines, l => Assert.StartsWith("ExchangePay: ", l.Message));
        Assert.Equal(4, lines.Select(l => l.Message).Distinct().Count());
        Assert.All(lines, l => Assert.Null(l.Exception));
    }

    // ---- What an invoice event means ----------------------------------------------------------------

    [Theory]
    [InlineData(InvoiceEvent.PaidInFull, "Paid")]
    [InlineData(InvoiceEvent.PaidAfterExpiration, "Paid")]
    [InlineData(InvoiceEvent.Confirmed, "Paid")]
    [InlineData(InvoiceEvent.Completed, "Paid")]
    [InlineData(InvoiceEvent.MarkedCompleted, "Paid")]
    [InlineData(InvoiceEvent.Expired, "Ended")]
    [InlineData(InvoiceEvent.ExpiredPaidPartial, "Ended")]
    [InlineData(InvoiceEvent.MarkedInvalid, "Ended")]
    [InlineData(InvoiceEvent.FailedToConfirm, "Ended")]
    [InlineData(InvoiceEvent.ReceivedPayment, "PaymentReceived")]
    [InlineData(InvoiceEvent.Created, "None")]
    // One payment of an invoice became final: the invoice itself announces that with its own events.
    [InlineData(InvoiceEvent.PaymentSettled, "None")]
    [InlineData(InvoiceEvent.Refund, "None")]
    [InlineData("invoice_somethingNew", "None")]
    [InlineData("INVOICE_PAIDINFULL", "None")]
    [InlineData("", "None")]
    [InlineData(null, "None")]
    public void An_invoice_event_means_one_thing_for_the_claims_of_its_invoice(string? name, string effect)
    {
        Assert.Equal(effect, InvoiceEventListener.EffectOf(name).ToString());
    }

    [Fact]
    public void Every_invoice_event_BTCPay_Server_has_was_decided_on()
    {
        // A name BTCPay Server adds later fails this test, so that somebody decides what it means for a claim.
        var names = typeof(InvoiceEvent).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(names.Order(), PaidEvents.Concat(EndedEvents).Concat(OtherEvents).Append(InvoiceEvent.ReceivedPayment).Order());
        Assert.Equal(names.Order(), InvoiceEvent.EventCodes.Keys.Order());
    }

    // ---- The listener on BTCPay Server's own events and invoices --------------------------------------

    /// <summary>An invoice of BTCPay Server whose payer picked a network: an account is claimed for it.</summary>
    private sealed record Claimed(StoreData Store, Checkout.Created Invoice, ReservationData Claim, TestAccount Account)
    {
        public string Id => Invoice.Id;
    }

    private static async Task<Claimed> ClaimedAsync(Checkout checkout, StoreData? store = null, decimal price = 100m)
    {
        store ??= await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id);
        var created = await checkout.CreateInvoiceAsync(store, price);
        Assert.True(await checkout.ActivateAsync(created.Id), await checkout.InvoiceLogTextAsync(created.Id));
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(created.Id, "tron")).Status);
        var claim = Assert.Single(await checkout.Host.AllReservationsAsync(), r => r.InvoiceId == created.Id && r.Active);
        return new Claimed(store, created, claim, account);
    }

    /// <summary>Publishes an event the way BTCPay Server does and waits until the listener is through with it.</summary>
    private static async Task PublishAsync(Checkout checkout, InvoiceEventListener listener, string invoiceId, string name)
    {
        checkout.Events.Publish(new InvoiceEvent(await checkout.InvoiceAsync(invoiceId), name));
        await listener.WaitForPendingEventsAsync(Cancel);
    }

    private static async Task<DateTimeOffset> ReleaseAtAsync(TestHost host, ReservationData claim) =>
        (await host.Reservations.GetAsync(claim.Id))!.ReleaseAt;

    [Fact]
    public async Task Every_event_that_means_paid_plans_the_release_after_the_cooldown()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var claimed = await ClaimedAsync(checkout);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);

        foreach (var name in PaidEvents)
        {
            // The claim as it was before the event, at a later moment each time.
            await host.Reservations.PostponeAsync(claimed.Claim.Id, claimed.Claim.ReleaseAt, claimed.Claim.LateUntil);
            host.Advance(TimeSpan.FromSeconds(30));

            await PublishAsync(checkout, listener, claimed.Id, name);

            Assert.Equal(host.Now.AddMinutes(2), await ReleaseAtAsync(host, claimed.Claim));
        }
        Assert.True((await host.Reservations.GetAsync(claimed.Claim.Id))!.Active);
        Assert.Empty(host.Logs.Of<InvoiceEventListener>());
    }

    [Fact]
    public async Task Every_event_that_ends_an_invoice_unpaid_plans_the_release_after_the_grace_time()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        await host.SaveSettingsAsync(store.Id, s => s.ReleaseGraceMinutes = 7);
        var claimed = await ClaimedAsync(checkout, store);
        Assert.Equal(claimed.Invoice.Invoice.ExpirationTime.AddMinutes(7), claimed.Claim.ReleaseAt);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);

        foreach (var name in EndedEvents)
        {
            await host.Reservations.PostponeAsync(claimed.Claim.Id, claimed.Claim.ReleaseAt, claimed.Claim.LateUntil);
            host.Advance(TimeSpan.FromSeconds(30));

            await PublishAsync(checkout, listener, claimed.Id, name);

            // A payment that is on its way when the invoice ends still finds its invoice.
            Assert.Equal(host.Now.AddMinutes(7), await ReleaseAtAsync(host, claimed.Claim));
        }
        Assert.True((await host.Reservations.GetAsync(claimed.Claim.Id))!.Active);
    }

    private static DepositPayment Payment(TestHost host, string invoiceId, ExchangePayPromptDetails details, decimal amount) => new()
    {
        InvoiceId = invoiceId,
        PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
        PaymentId = "pay-" + invoiceId,
        Asset = "USDT",
        Amount = amount,
        Status = RecordedPaymentStatus.Settled,
        ReceivedAt = host.Now,
        Destination = details.Address,
        Details = new ExchangePayPaymentDetails
        {
            Exchange = details.Exchange, AccountId = details.AccountId, AccountLabel = details.AccountLabel, NetworkId = details.NetworkId,
            NetworkName = details.NetworkName, DepositId = "dep-1", TxId = "tx-dep-1", State = DepositState.Settled,
            RawStatus = "success", AssignedManually = true
        }
    };

    [Fact]
    public async Task A_payment_that_leaves_an_exact_amount_invoice_partly_paid_changes_the_amount_asked_for()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        await host.SaveSettingsAsync(store.Id, s => s.Mode = MatchMode.ExactAmount);
        var claimed = await ClaimedAsync(checkout, store);
        var first = await checkout.DetailsAsync(claimed.Id);
        Assert.Equal(100m, first.ExpectedAmount);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);

        // BTCPay Server announces the payment itself when it is written into the invoice.
        Assert.Equal(PaymentRecordOutcome.Added, await host.Get<IPaymentRecorder>().AddAsync(Payment(host, claimed.Id, first, 40m), Cancel));
        Assert.Contains(checkout.PublishedOf<InvoiceEvent>(), e => e.Name == InvoiceEvent.ReceivedPayment && e.InvoiceId == claimed.Id);
        await listener.WaitForPendingEventsAsync(Cancel);

        var details = await checkout.DetailsAsync(claimed.Id);
        Assert.Equal(60m, details.ExpectedAmount);
        Assert.Equal(first.Address, details.Address);
        Assert.NotEqual(first.ReservationId, details.ReservationId);
        var claims = (await host.AllReservationsAsync()).Where(r => r.InvoiceId == claimed.Id).ToList();
        Assert.Equal(2, claims.Count);
        Assert.False(claims.Single(r => r.Id == first.ReservationId).Active);
        var renewed = claims.Single(r => r.Id == details.ReservationId);
        Assert.True(renewed.Active);
        Assert.Equal(60m, renewed.ExpectedAmount);
        Assert.Empty(host.Logs.Of<InvoiceEventListener>());
    }

    [Fact]
    public async Task Events_that_change_nothing_for_a_claim_cost_no_database_call()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var checkout = await Checkout.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var host = checkout.Host;
        // A store that takes nothing through the plugin: its invoices have no payment method of the plugin.
        var foreign = await checkout.CreateInvoiceAsync(await checkout.AddStoreAsync(NewStoreId(), assets: []));
        Assert.Empty(foreign.Invoice.GetPaymentPrompts());
        var claimed = await ClaimedAsync(checkout);
        var mine = await checkout.InvoiceAsync(claimed.Id);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);
        var opened = flaky.Opened;
        // Any use of the plugin's database from here on would fail, and be logged.
        flaky.FailNext = 1000;

        foreach (var name in InvoiceEvent.EventCodes.Keys)
            checkout.Events.Publish(new InvoiceEvent(foreign.Invoice, name));
        foreach (var name in OtherEvents)
            checkout.Events.Publish(new InvoiceEvent(mine, name));
        await listener.WaitForPendingEventsAsync(Cancel);

        Assert.Equal(1000, flaky.FailNext);
        Assert.Equal(opened, flaky.Opened);
        Assert.Empty(host.Logs.Of<InvoiceEventListener>());
        flaky.FailNext = 0;
        Assert.Equal(claimed.Claim.ReleaseAt, await ReleaseAtAsync(host, claimed.Claim));
    }

    [Fact]
    public async Task An_event_that_cannot_be_handled_is_logged_and_the_next_one_is_handled()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var checkout = await Checkout.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var host = checkout.Host;
        var claimed = await ClaimedAsync(checkout);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);
        host.Advance(TimeSpan.FromMinutes(1));

        flaky.FailNext = 1;
        await PublishAsync(checkout, listener, claimed.Id, InvoiceEvent.PaidInFull);

        Assert.Equal(0, flaky.FailNext);
        var error = Assert.Single(host.Logs.Of<InvoiceEventListener>());
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Equal($"Invoice {claimed.Id}: handling 'invoice_paidInFull' failed", error.Message);
        Assert.Contains(DatabaseDown, error.Exception);
        // The claim keeps the release that was planned for it: nothing is given back early because of an error.
        Assert.Equal(claimed.Claim.ReleaseAt, await ReleaseAtAsync(host, claimed.Claim));

        await PublishAsync(checkout, listener, claimed.Id, InvoiceEvent.Confirmed);

        Assert.Equal(host.Now.AddMinutes(2), await ReleaseAtAsync(host, claimed.Claim));
        Assert.Single(host.Logs.Of<InvoiceEventListener>());
    }

    [Fact]
    public async Task An_event_whose_handling_gives_up_by_itself_is_logged_like_any_other_failure()
    {
        var scripted = new ScriptedDatabase(database.Factory);
        await using var checkout = await Checkout.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        var host = checkout.Host;
        var claimed = await ClaimedAsync(checkout);
        var listener = host.Get<InvoiceEventListener>();
        await using var running = await Running.StartAsync(listener);
        host.Advance(TimeSpan.FromMinutes(1));

        scripted.Script(attempt =>
        {
            if (attempt == 1)
                throw GaveUp();
        });
        await PublishAsync(checkout, listener, claimed.Id, InvoiceEvent.PaidInFull);
        scripted.Clear();

        // Said by the plugin, with the invoice and the event: nobody stopped the server.
        var error = Assert.Single(host.Logs.Of<InvoiceEventListener>());
        Assert.Equal((LogLevel.Error, $"Invoice {claimed.Id}: handling 'invoice_paidInFull' failed"), (error.Level, error.Message));
        Assert.Contains(GaveUpByItself, error.Exception);
        Assert.Equal(claimed.Claim.ReleaseAt, await ReleaseAtAsync(host, claimed.Claim));
    }

    [Fact]
    public async Task What_an_event_that_was_missed_should_have_done_is_made_up_for_at_the_next_start()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var checkout = await Checkout.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var host = checkout.Host;
        var claimed = await ClaimedAsync(checkout);
        var listener = host.Get<InvoiceEventListener>();
        await listener.StartAsync(Cancel);
        await checkout.SetStatusAsync(claimed.Id, InvoiceStatus.Settled);
        flaky.FailNext = 1;
        await PublishAsync(checkout, listener, claimed.Id, InvoiceEvent.Completed);
        await listener.StopAsync(Cancel);
        Assert.Equal(claimed.Claim.ReleaseAt, await ReleaseAtAsync(host, claimed.Claim));

        // The server is started again a minute later.
        host.Advance(TimeSpan.FromMinutes(1));
        await new ReconcileStartupTask(host.Reconciler, host.Logs.For<ReconcileStartupTask>()).ExecuteAsync(Cancel);

        Assert.Equal(host.Now.AddMinutes(2), await ReleaseAtAsync(host, claimed.Claim));
    }

    [Fact]
    public async Task The_listener_hears_events_only_between_its_start_and_its_stop()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var claimed = await ClaimedAsync(checkout);
        var invoice = await checkout.InvoiceAsync(claimed.Id);
        var listener = host.Get<InvoiceEventListener>();

        // Before the start nobody listens, and what was said then is not repeated later.
        checkout.Events.Publish(new InvoiceEvent(invoice, InvoiceEvent.PaidInFull));
        await listener.StartAsync(Cancel);
        await listener.WaitForPendingEventsAsync(Cancel);
        Assert.Equal(claimed.Claim.ReleaseAt, await ReleaseAtAsync(host, claimed.Claim));

        checkout.Events.Publish(new InvoiceEvent(invoice, InvoiceEvent.Expired));
        await listener.WaitForPendingEventsAsync(Cancel);
        var planned = host.Now.AddMinutes(10);
        Assert.Equal(planned, await ReleaseAtAsync(host, claimed.Claim));

        await listener.StopAsync(Cancel);
        host.Advance(TimeSpan.FromMinutes(1));
        // Heard, this would move the release to two minutes from now.
        checkout.Events.Publish(new InvoiceEvent(invoice, InvoiceEvent.PaidInFull));
        Assert.Equal(planned, await ReleaseAtAsync(host, claimed.Claim));
    }

    // ---- The start-up check ---------------------------------------------------------------------------

    private static ReconcileStartupTask ReconcileTask(TestHost host) =>
        new(host.Reconciler, host.Logs.For<ReconcileStartupTask>());

    [Fact]
    public async Task At_start_up_BTCPay_Server_s_own_invoices_decide_what_becomes_of_the_claims()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var start = host.Now;
        var claims = new Dictionary<string, Claimed>();
        foreach (var name in new[] { "new", "processing", "settled", "expired", "invalid", "deleted", "archived" })
            claims[name] = await ClaimedAsync(checkout, store);
        Assert.All(claims.Values, c => Assert.Equal(start.AddMinutes(25), c.Claim.ReleaseAt));

        // All of this happened while the server was down.
        host.Advance(TimeSpan.FromMinutes(1));
        await checkout.SetStatusAsync(claims["processing"].Id, InvoiceStatus.Processing);
        await checkout.SetStatusAsync(claims["settled"].Id, InvoiceStatus.Settled);
        await checkout.SetStatusAsync(claims["expired"].Id, InvoiceStatus.Expired);
        await checkout.SetStatusAsync(claims["invalid"].Id, InvoiceStatus.Invalid);
        await using (var db = checkout.BTCPayDatabase.CreateContext())
            Assert.Equal(1, await db.Invoices.Where(i => i.Id == claims["deleted"].Id).ExecuteDeleteAsync(Cancel));
        // An invoice the merchant only put out of sight is still there, and its payer may still pay it.
        Assert.True(await checkout.Invoices.ToggleInvoiceArchival(store.Id, claims["archived"].Id, true));

        await ReconcileTask(host).ExecuteAsync(Cancel);

        async Task<ReservationData> RowAsync(string name) => (await host.Reservations.GetAsync(claims[name].Claim.Id))!;
        Assert.Equal((true, start.AddMinutes(25)), ((await RowAsync("new")).Active, (await RowAsync("new")).ReleaseAt));
        Assert.Equal((true, start.AddMinutes(25)), ((await RowAsync("archived")).Active, (await RowAsync("archived")).ReleaseAt));
        Assert.Equal((true, host.Now.AddMinutes(2)), ((await RowAsync("processing")).Active, (await RowAsync("processing")).ReleaseAt));
        Assert.Equal((true, host.Now.AddMinutes(2)), ((await RowAsync("settled")).Active, (await RowAsync("settled")).ReleaseAt));
        Assert.Equal((true, host.Now.AddMinutes(10)), ((await RowAsync("expired")).Active, (await RowAsync("expired")).ReleaseAt));
        Assert.Equal((true, host.Now.AddMinutes(10)), ((await RowAsync("invalid")).Active, (await RowAsync("invalid")).ReleaseAt));
        // Nothing can be credited to an invoice that no longer exists.
        var gone = await RowAsync("deleted");
        Assert.Equal((false, (DateTimeOffset?)host.Now), (gone.Active, gone.ReleasedAt));
        var said = Assert.Single(host.Logs.Of<ReconcileStartupTask>());
        Assert.Equal((LogLevel.Information, "ExchangePay: 5 reservation(s) brought in line with their invoices"), (said.Level, said.Message));
        var reason = Assert.Single(host.Logs.Of<ReservationReconciler>());
        Assert.Equal((LogLevel.Information, $"Invoice {claims["deleted"].Id} no longer exists; its claims were given back"), (reason.Level, reason.Message));

        // From here on the releaser gives each claim back when its time has come.
        host.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(2, await host.Releaser.RunAsync(Cancel));
        Assert.False((await RowAsync("processing")).Active);
        Assert.False((await RowAsync("settled")).Active);
        host.Advance(TimeSpan.FromMinutes(8));
        Assert.Equal(2, await host.Releaser.RunAsync(Cancel));
        Assert.False((await RowAsync("expired")).Active);
        Assert.False((await RowAsync("invalid")).Active);
        // The two invoices that are still waiting keep their claims until their own expiry and grace time are over.
        host.Time.Now = start.AddMinutes(25) - TimeSpan.FromSeconds(1);
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        host.Time.Now = start.AddMinutes(25);
        Assert.Equal(2, await host.Releaser.RunAsync(Cancel));
        Assert.DoesNotContain(await host.AllReservationsAsync(), r => r.Active);
    }

    [Fact]
    public void Every_status_of_a_BTCPay_Server_invoice_has_a_stage()
    {
        var expected = new Dictionary<InvoiceStatus, InvoiceStage>
        {
            [InvoiceStatus.New] = InvoiceStage.Open,
            [InvoiceStatus.Processing] = InvoiceStage.Paid,
            [InvoiceStatus.Settled] = InvoiceStage.Settled,
            [InvoiceStatus.Expired] = InvoiceStage.Expired,
            [InvoiceStatus.Invalid] = InvoiceStage.Invalid
        };

        // A status BTCPay Server adds later fails here, so that somebody decides what it means.
        Assert.Equal(Enum.GetValues<InvoiceStatus>().Order(), expected.Keys.Order());
        Assert.All(expected, pair => Assert.Equal(pair.Value, BTCPayInvoiceLookup.ToStage(pair.Key)));
    }

    [Fact]
    public async Task Invoices_are_looked_up_together_whatever_their_number()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var real = new List<Checkout.Created>();
        for (var i = 0; i < 3; i++)
            real.Add(await checkout.CreateInvoiceAsync(store, 10m + i));
        await checkout.SetStatusAsync(real[1].Id, InvoiceStatus.Settled);
        Assert.True(await checkout.Invoices.ToggleInvoiceArchival(store.Id, real[2].Id, true));
        // More ids than one query takes, the three real ones far apart and one of them asked for twice.
        var ids = Enumerable.Range(0, 450).Select(i => "unknown-" + i).ToList();
        (ids[0], ids[250], ids[449]) = (real[0].Id, real[1].Id, real[2].Id);
        ids.Add(real[0].Id);
        var lookup = Assert.IsType<BTCPayInvoiceLookup>(checkout.Host.Get<IInvoiceLookup>());

        var found = await lookup.GetManyAsync(ids, Cancel);

        Assert.Equal(real.Select(r => r.Id).Order(), found.Keys.Order());
        var first = found[real[0].Id];
        Assert.Equal((real[0].Id, store.Id, InvoiceStage.Open), (first.Id, first.StoreId, first.Stage));
        Assert.Equal((real[0].Invoice.ExpirationTime, real[0].Invoice.MonitoringExpiration), (first.ExpiresAt, first.MonitoringUntil));
        Assert.Equal((10m, "USD"), (first.Price, first.Currency));
        Assert.Equal(ExchangePayAssets.IdOf("USDT"), Assert.Single(first.PaymentMethodIds));
        Assert.Equal(InvoiceStage.Settled, found[real[1].Id].Stage);
        Assert.Equal(InvoiceStage.Open, found[real[2].Id].Stage);

        Assert.Empty(await lookup.GetManyAsync([], Cancel));
        Assert.Null(await lookup.GetAsync("unknown-1", Cancel));
        Assert.Equal(InvoiceStage.Settled, (await lookup.GetAsync(real[1].Id, Cancel))!.Stage);
    }

    [Fact]
    public async Task An_invoice_row_BTCPay_Server_cannot_read_costs_only_its_own_claim()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var broken = await ClaimedAsync(checkout, store);
        var expired = await ClaimedAsync(checkout, store);
        var deleted = await ClaimedAsync(checkout, store);
        host.Advance(TimeSpan.FromMinutes(1));
        await checkout.SetStatusAsync(expired.Id, InvoiceStatus.Expired);
        await using (var db = checkout.BTCPayDatabase.CreateContext())
        {
            Assert.Equal(1, await db.Invoices.Where(i => i.Id == deleted.Id).ExecuteDeleteAsync(Cancel));
            // A status this BTCPay Server does not know: the row is there, and no invoice can be made of it.
            Assert.Equal(1, await db.Invoices.Where(i => i.Id == broken.Id)
                .ExecuteUpdateAsync(row => row.SetProperty(i => i.Status, "NoSuchStatus"), Cancel));
        }

        // What BTCPay Server's own repository does with such a row. The pretend server of the other tests
        // only models this: the question about several invoices fails as a whole, the question about the
        // row alone fails, every other invoice alone is answered for, and an invoice that is gone is no
        // failure but no invoice.
        var lookup = Assert.IsType<BTCPayInvoiceLookup>(host.Get<IInvoiceLookup>());
        var together = await Assert.ThrowsAsync<ArgumentException>(() => lookup.GetManyAsync([expired.Id, broken.Id, deleted.Id], Cancel));
        Assert.Contains("NoSuchStatus", together.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => lookup.GetAsync(broken.Id, Cancel));
        Assert.Equal(InvoiceStage.Expired, (await lookup.GetAsync(expired.Id, Cancel))!.Stage);
        Assert.Null(await lookup.GetAsync(deleted.Id, Cancel));
        Assert.Equal(expired.Id, Assert.Single(await lookup.GetManyAsync([expired.Id, deleted.Id], Cancel)).Key);

        // The start-up check deals with the other two and leaves the claim of the broken one alone.
        await ReconcileTask(host).ExecuteAsync(Cancel);

        async Task<ReservationData> RowAsync(Claimed claimed) => (await host.Reservations.GetAsync(claimed.Claim.Id))!;
        Assert.Equal((true, broken.Claim.ReleaseAt), ((await RowAsync(broken)).Active, (await RowAsync(broken)).ReleaseAt));
        Assert.Equal((true, host.Now.AddMinutes(10)), ((await RowAsync(expired)).Active, (await RowAsync(expired)).ReleaseAt));
        Assert.False((await RowAsync(deleted)).Active);
        var said = Assert.Single(host.Logs.Of<ReconcileStartupTask>());
        Assert.Equal((LogLevel.Information, "ExchangePay: 2 reservation(s) brought in line with their invoices"), (said.Level, said.Message));
        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal((typeof(ReservationReconciler).FullName, $"Invoice {broken.Id}: BTCPay Server could not be asked about it at start-up, so its claims stay as they are"),
            (error.Category, error.Message));
        Assert.Contains("NoSuchStatus", error.Exception);

        // The releaser gives the expired one back when it is due and keeps the broken one, whose invoice
        // may have been paid for all it knows.
        host.Time.Now = broken.Claim.ReleaseAt;
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await RowAsync(expired)).Active);
        Assert.True((await RowAsync(broken)).Active);
        var kept = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.StartsWith($"Invoice {broken.Id}: BTCPay Server could not be asked about it, so its claim on account {broken.Claim.AccountId} for USDT is kept for now.", kept.Message);
        Assert.Contains("NoSuchStatus", kept.Exception);

        // And it gives the broken one back once BTCPay Server no longer watches that invoice.
        Assert.Equal(broken.Invoice.Invoice.MonitoringExpiration, broken.Claim.LateUntil);
        host.Time.Now = broken.Claim.LateUntil.AddSeconds(1);
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await RowAsync(broken)).Active);
        var warning = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);
        Assert.Equal(GivenBackUnread(broken.Claim), warning.Message);
    }

    [Fact]
    public async Task The_start_up_task_says_what_it_changed_and_nothing_when_all_was_in_order()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var task = ReconcileTask(host);

        await task.ExecuteAsync(Cancel);
        Assert.Empty(host.Logs.Of<ReconcileStartupTask>());

        host.SetStage("inv-1", InvoiceStage.Paid);
        await task.ExecuteAsync(Cancel);
        var line = Assert.Single(host.Logs.Of<ReconcileStartupTask>());
        Assert.Equal((LogLevel.Information, "ExchangePay: 1 reservation(s) brought in line with their invoices"), (line.Level, line.Message));

        await task.ExecuteAsync(Cancel);
        Assert.Single(host.Logs.Of<ReconcileStartupTask>());
    }

    [Fact]
    public async Task At_start_up_every_claim_of_an_invoice_that_is_gone_is_given_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-gone", "USDT", "USDC");
        var usdt = await host.ReserveAsync(Store, "inv-gone", "USDT");
        var usdc = await host.ReserveAsync(Store, "inv-gone", "USDC");
        var invalid = await host.ReserveAsync(Store, "inv-invalid");

        host.Advance(TimeSpan.FromMinutes(1));
        host.Invoices.Remove("inv-gone");
        host.SetStage("inv-invalid", InvoiceStage.Invalid);
        var changed = await host.Fork().Reconciler.RunAsync(Cancel);

        Assert.Equal(3, changed);
        foreach (var claim in new[] { usdt, usdc })
        {
            var row = (await host.Reservations.GetAsync(claim.Id))!;
            Assert.Equal((false, (DateTimeOffset?)host.Now), (row.Active, row.ReleasedAt));
        }
        var kept = (await host.Reservations.GetAsync(invalid.Id))!;
        Assert.Equal((true, host.Now.AddMinutes(10)), (kept.Active, kept.ReleaseAt));
        // Said once for the invoice, not once for every claim.
        var line = Assert.Single(host.Logs.Of<ReservationReconciler>());
        Assert.Equal("Invoice inv-gone no longer exists; its claims were given back", line.Message);
    }

    [Fact]
    public async Task At_start_up_a_claim_of_a_gone_invoice_that_cannot_be_given_back_does_not_keep_its_other_claims()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-gone", "USDT", "USDC");
        var usdt = await host.ReserveAsync(Store, "inv-gone", "USDT");
        var usdc = await host.ReserveAsync(Store, "inv-gone", "USDC");
        host.Advance(TimeSpan.FromMinutes(1));
        host.Invoices.Remove("inv-gone");

        int changed;
        await using (await database.RefuseUpdatesAsync("Reservations", $"NEW.\"Id\" = '{usdt.Id}'"))
            changed = await host.Fork().Reconciler.RunAsync(Cancel);

        // Whichever of the two the check came to first: the other one was given back and is counted.
        Assert.Equal(1, changed);
        var kept = (await host.Reservations.GetAsync(usdt.Id))!;
        Assert.Equal((true, usdt.ReleaseAt), (kept.Active, kept.ReleaseAt));
        Assert.False((await host.Reservations.GetAsync(usdc.Id))!.Active);
        // One line for the invoice, and it does not say that its claims were given back.
        var error = Assert.Single(host.Logs.Of<ReservationReconciler>());
        Assert.Equal((LogLevel.Error, "Invoice inv-gone no longer exists, but 1 of its 2 claim(s) could not be given back at start-up. " +
                                      "What could not be given back stays as it is and is given back when it is due"), (error.Level, error.Message));
        Assert.Contains("The test refuses this row.", error.Exception);

        // The releaser gives it back when its time has come: the invoice is gone for the releaser as well.
        host.Time.Now = usdt.ReleaseAt;
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await host.Reservations.GetAsync(usdt.Id))!.Active);
    }

    [Fact]
    public async Task At_start_up_nothing_is_said_about_a_gone_invoice_whose_claim_somebody_else_gave_back_in_the_meantime()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-gone");
        host.Advance(TimeSpan.FromMinutes(1));
        host.Invoices.Remove("inv-gone");
        var restart = host.Fork();
        // Another process of the server gives the claim back after this one has read the claims and before
        // it acts on what it read.
        var asked = 0;
        lookup.Before = async _ =>
        {
            if (Interlocked.Increment(ref asked) == 1)
                Assert.True(await host.Reservations.ReleaseAsync(claim.Id, Cancel));
        };

        Assert.Equal(0, await restart.Reconciler.RunAsync(Cancel));

        Assert.False((await host.Reservations.GetAsync(claim.Id))!.Active);
        // This check gave nothing back, so it does not say that it did.
        Assert.Empty(host.Logs.Of<ReservationReconciler>());
    }

    [Fact]
    public async Task A_run_of_the_releaser_that_fails_at_the_end_of_the_start_up_check_does_not_make_the_check_a_failure()
    {
        var (host, scripted, claims) = await PaidWhileDownAsync(invoices: 1);
        await using var _ = host;
        // The claims are read and the invoice is dealt with, which takes a look at the store's settings:
        // what is kept of them in memory is a minute old. Then the database fails once, for the
        // releaser's read of what is due, which ends the check.
        scripted.Script(attempt =>
        {
            if (attempt == 4)
                throw new InvalidOperationException(DatabaseDown);
        });

        await ReconcileTask(host).ExecuteAsync(Cancel);

        Assert.Equal(4, scripted.Attempts);
        scripted.Clear();
        // The check did its work and says so.
        Assert.Equal(host.Now.AddMinutes(2), await ReleaseAtAsync(host, claims[0]));
        var told = Assert.Single(host.Logs.Of<ReconcileStartupTask>());
        Assert.Equal((LogLevel.Information, "ExchangePay: 1 reservation(s) brought in line with their invoices"), (told.Level, told.Message));
        // What failed is reported as what it is: a run of the releaser, which comes again in fifteen seconds.
        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal((typeof(ReservationReleaser).FullName, ReleaseFailed), (error.Category, error.Message));
        Assert.Contains(DatabaseDown, error.Exception);

        // The periodic run that follows knows that the fault was said, and says that it is over.
        await host.Releaser.Do(Cancel);
        Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Message == "Releasing due reservations works again");
    }

    private async Task<(TestHost Host, FaultyInvoiceLookup Lookup)> HostWithLookupAsync()
    {
        FaultyInvoiceLookup? lookup = null;
        var host = await TestHost.CreateAsync(database, configure: services =>
        {
            // A fork of the host, a second server process, asks the same BTCPay Server with the same faults.
            lookup ??= new FaultyInvoiceLookup((IInvoiceLookup)services.Last(d => d.ServiceType == typeof(IInvoiceLookup)).ImplementationInstance!);
            services.AddSingleton<IInvoiceLookup>(lookup);
        });
        return (host, lookup!);
    }

    [Fact]
    public async Task A_start_up_check_that_cannot_read_the_invoices_does_not_keep_the_server_from_starting()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.SetStage("inv-1", InvoiceStage.Paid);
        lookup.Down = true;

        // The way BTCPay Server runs its start-up tasks: one after the other, and an exception ends the start.
        IStartupTask[] tasks = [ReconcileTask(host), new StartupReport(host.Assets, NoRules, new PayoutSupport(null), host.Logs.For<StartupReport>())];
        foreach (var task in tasks)
            await task.ExecuteAsync(Cancel);

        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal(typeof(ReservationReconciler).FullName, error.Category);
        Assert.Equal("Invoice inv-1: BTCPay Server could not be asked about it at start-up, so its claims stay as they are", error.Message);
        Assert.Contains(FaultyInvoiceLookup.DownError, error.Exception);
        // The task after it ran as always.
        Assert.Contains(host.Logs.Of<StartupReport>(), l => l.Level == LogLevel.Information);
        // The claim is as it was: when in doubt it stays with its invoice until its planned time.
        var row = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, claim.ReleaseAt), (row.Active, row.ReleaseAt));
    }

    [Fact]
    public async Task A_start_up_check_that_cannot_read_the_claims_does_not_keep_the_server_from_starting()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.SetStage("inv-1", InvoiceStage.Paid);
        flaky.FailNext = 1;

        await ReconcileTask(host).ExecuteAsync(Cancel);

        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal((typeof(ReconcileStartupTask).FullName, ReconcileFailed), (error.Category, error.Message));
        Assert.Contains(DatabaseDown, error.Exception);
        var row = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, claim.ReleaseAt), (row.Active, row.ReleaseAt));
    }

    [Fact]
    public async Task At_start_up_an_invoice_whose_claims_cannot_be_dealt_with_does_not_hold_up_the_others()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 3; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
        }
        host.Advance(TimeSpan.FromMinutes(1));
        foreach (var claim in claims)
            host.SetStage(claim.InvoiceId, InvoiceStage.Paid);
        // Reading the claims, and planning the first release with the store's settings, work. Then the
        // database fails once, for the second invoice.
        var restart = host.Fork();
        (flaky.LetThrough, flaky.FailNext) = (3, 1);

        await ReconcileTask(restart).ExecuteAsync(Cancel);

        Assert.Equal(0, flaky.FailNext);
        // The check went on after the invoice it could not deal with, and names it.
        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal(typeof(ReservationReconciler).FullName, error.Category);
        Assert.Matches("^Invoice inv-[123]: its claims could not be brought in line with it at start-up, so they stay as they are$", error.Message);
        Assert.Contains(DatabaseDown, error.Exception);
        var told = Assert.Single(host.Logs.Of<ReconcileStartupTask>());
        Assert.Equal((LogLevel.Information, "ExchangePay: 2 reservation(s) brought in line with their invoices"), (told.Level, told.Message));
        var rows = new List<ReservationData>();
        foreach (var claim in claims)
            rows.Add((await host.Reservations.GetAsync(claim.Id))!);
        Assert.All(rows, r => Assert.True(r.Active));
        // Two were planned for the cooldown. The third still has the release of its invoice's expiry: nothing
        // is lost, and the releaser gives all three back when their time has come.
        var failed = Assert.Single(rows, r => error.Message.StartsWith($"Invoice {r.InvoiceId}:", StringComparison.Ordinal));
        Assert.Equal(claims.Single(c => c.Id == failed.Id).ReleaseAt, failed.ReleaseAt);
        Assert.All(rows.Where(r => r.Id != failed.Id), r => Assert.Equal(host.Now.AddMinutes(2), r.ReleaseAt));
        host.Time.Now = claims.Max(c => c.ReleaseAt);
        Assert.Equal(3, await restart.Releaser.RunAsync(Cancel));
    }

    [Fact]
    public async Task At_start_up_the_claims_of_an_invoice_that_cannot_be_read_stay_as_they_are()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        for (var i = 0; i < 3; i++)
            await host.AddAccountAsync(Store);
        var broken = await host.ReserveAsync(Store, "inv-broken");
        var paid = await host.ReserveAsync(Store, "inv-paid");
        var gone = await host.ReserveAsync(Store, "inv-gone");
        host.Advance(TimeSpan.FromMinutes(1));
        host.SetStage("inv-paid", InvoiceStage.Paid);
        host.Invoices.Remove("inv-gone");
        // Not known to the pretend server either: an invoice that cannot be read must not pass for one that is gone.
        host.Invoices.Remove("inv-broken");
        lookup.Unreadable.Add("inv-broken");

        var changed = await host.Reconciler.RunAsync(Cancel);

        Assert.Equal(2, changed);
        var kept = (await host.Reservations.GetAsync(broken.Id))!;
        Assert.Equal((true, broken.ReleaseAt), (kept.Active, kept.ReleaseAt));
        Assert.Equal(host.Now.AddMinutes(2), (await host.Reservations.GetAsync(paid.Id))!.ReleaseAt);
        Assert.False((await host.Reservations.GetAsync(gone.Id))!.Active);
        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal(typeof(ReservationReconciler).FullName, error.Category);
        Assert.Equal("Invoice inv-broken: BTCPay Server could not be asked about it at start-up, so its claims stay as they are", error.Message);
        Assert.Contains("Invoice inv-broken cannot be read.", error.Exception);
    }

    [Fact]
    public async Task A_start_up_check_that_fails_for_many_invoices_names_three_and_lists_the_rest()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 6; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
        }
        host.Advance(TimeSpan.FromMinutes(1));
        foreach (var claim in claims)
            host.SetStage(claim.InvoiceId, InvoiceStage.Paid);
        foreach (var claim in claims.Take(5))
            lookup.Unreadable.Add(claim.InvoiceId);

        Assert.Equal(1, await host.Reconciler.RunAsync(Cancel));

        var errors = host.Logs.Of<ReservationReconciler>().Where(l => l.Level == LogLevel.Error).ToArray();
        Assert.Equal(4, errors.Length);
        Assert.Equal(3, errors.Count(e => e.Message.EndsWith("BTCPay Server could not be asked about it at start-up, so its claims stay as they are", StringComparison.Ordinal)));
        // The other two are not passed over: the last line lists them, and what went wrong with each of
        // them is written where it does not bury the cause.
        var quiet = host.Logs.Of<ReservationReconciler>().Where(l => l.Level == LogLevel.Debug).ToArray();
        Assert.Equal(2, quiet.Length);
        Assert.All(quiet, l =>
        {
            Assert.Equal($"Invoice {l.Arguments[0]}: BTCPay Server could not be asked about it at start-up, so its claims stay as they are", l.Message);
            Assert.Contains($"Invoice {l.Arguments[0]} cannot be read.", l.Exception);
        });
        Assert.Equal(claims.Take(5).Select(c => c.InvoiceId).Order(), errors.Take(3).Concat(quiet).Select(l => l.Arguments[0]).Order());
        Assert.Equal("The claims of 2 more invoice(s) could not be brought in line with them at start-up and stay as they are: " +
                     $"{quiet[0].Arguments[0]}, {quiet[1].Arguments[0]}. What went wrong with each of them is logged at debug level.", errors[^1].Message);
        Assert.Equal(host.Now.AddMinutes(2), (await host.Reservations.GetAsync(claims[5].Id))!.ReleaseAt);
    }

    [Fact]
    public async Task A_start_up_check_that_fails_for_very_many_invoices_lists_twenty_and_counts_the_rest()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var beyond = ReservationReleaser.MaxFaultNames + 2;
        for (var i = 1; i <= ReservationReleaser.MaxFaultLines + beyond; i++)
        {
            await host.AddAccountAsync(Store);
            await host.ReserveAsync(Store, "inv-" + i);
        }
        host.Advance(TimeSpan.FromMinutes(1));
        lookup.Down = true;

        Assert.Equal(0, await host.Reconciler.RunAsync(Cancel));

        var errors = host.Logs.Of<ReservationReconciler>().Where(l => l.Level == LogLevel.Error).ToArray();
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, errors.Length);
        var quiet = host.Logs.Of<ReservationReconciler>().Where(l => l.Level == LogLevel.Debug).ToArray();
        Assert.Equal(beyond, quiet.Length);
        Assert.Equal($"The claims of {beyond} more invoice(s) could not be brought in line with them at start-up and stay as they are: " +
                     string.Join(", ", quiet.Take(ReservationReleaser.MaxFaultNames).Select(l => l.Arguments[0])) +
                     ", and 2 more. What went wrong with each of them is logged at debug level.", errors[^1].Message);
        Assert.Equal(20, ReservationReleaser.MaxFaultNames);
    }

    [Fact]
    public async Task Stopping_the_server_is_not_reported_as_a_failure()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.Time.Now = claim.ReleaseAt;
        var stopping = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReconcileTask(host).ExecuteAsync(stopping));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Releaser.Do(stopping));

        Assert.Empty(host.Logs.At(LogLevel.Error));
        Assert.True((await host.Reservations.GetAsync(claim.Id))!.Active);
    }

    /// <summary>A host whose database the test scripts, with claims of invoices that were paid a minute ago.</summary>
    private async Task<(TestHost Host, ScriptedDatabase Database, List<ReservationData> Claims)> PaidWhileDownAsync(int invoices)
    {
        var scripted = new ScriptedDatabase(database.Factory);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        var claims = new List<ReservationData>();
        for (var i = 1; i <= invoices; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
        }
        host.Advance(TimeSpan.FromMinutes(1));
        foreach (var claim in claims)
            host.SetStage(claim.InvoiceId, InvoiceStage.Paid);
        return (host, scripted, claims);
    }

    [Fact]
    public async Task A_call_that_gives_up_by_itself_at_start_up_is_a_failure_and_not_the_server_stopping()
    {
        var (host, scripted, _) = await PaidWhileDownAsync(invoices: 2);
        await using var _ = host;
        var task = ReconcileTask(host);

        // Reading the claims takes too long and is given up.
        scripted.Script(attempt =>
        {
            if (attempt == 1)
                throw GaveUp();
        });
        await task.ExecuteAsync(Cancel);

        var error = Assert.Single(host.Logs.At(LogLevel.Error));
        Assert.Equal((typeof(ReconcileStartupTask).FullName, ReconcileFailed), (error.Category, error.Message));
        Assert.Contains(GaveUpByItself, error.Exception);

        // The same while the second invoice is dealt with: it is named, and the check goes on. The first
        // one took two calls, its own and a look at the store's settings, which were a minute old.
        scripted.Script(attempt =>
        {
            if (attempt == 4)
                throw GaveUp();
        });
        await task.ExecuteAsync(Cancel);
        scripted.Clear();

        var named = Assert.Single(host.Logs.Of<ReservationReconciler>());
        Assert.Equal(LogLevel.Error, named.Level);
        Assert.Matches("^Invoice inv-[12]: its claims could not be brought in line with it at start-up, so they stay as they are$", named.Message);
        Assert.Contains(GaveUpByItself, named.Exception);
        var told = Assert.Single(host.Logs.Of<ReconcileStartupTask>(), l => l.Level == LogLevel.Information);
        Assert.Equal("ExchangePay: 1 reservation(s) brought in line with their invoices", told.Message);
    }

    [Fact]
    public async Task A_look_at_the_settings_that_fails_at_start_up_leaves_that_invoice_as_it_is_and_the_check_goes_on()
    {
        var (host, scripted, claims) = await PaidWhileDownAsync(invoices: 2);
        await using var _ = host;
        // The claims are read. Dealing with the first invoice needs the store's settings, and what is kept
        // of them in memory is a minute old: the look at the database for them fails.
        scripted.Script(attempt =>
        {
            if (attempt == 3)
                throw new InvalidOperationException(DatabaseDown);
        });

        await ReconcileTask(host).ExecuteAsync(Cancel);

        // The second invoice asked for the settings anew and got them: its own call and the look. The
        // releaser's read of what is due ends the check.
        Assert.Equal(6, scripted.Attempts);
        scripted.Clear();
        var named = Assert.Single(host.Logs.Of<ReservationReconciler>());
        Assert.Equal(LogLevel.Error, named.Level);
        Assert.Matches("^Invoice inv-[12]: its claims could not be brought in line with it at start-up, so they stay as they are$", named.Message);
        Assert.Contains(DatabaseDown, named.Exception);
        var planned = new List<DateTimeOffset>();
        foreach (var claim in claims)
            planned.Add(await ReleaseAtAsync(host, claim));
        Assert.Equal(1, planned.Count(p => p == host.Now.AddMinutes(2)));
        Assert.Equal(1, planned.Count(p => p == claims[0].ReleaseAt));
    }

    [Fact]
    public async Task A_server_that_is_stopped_in_the_middle_of_the_start_up_check_ends_it_without_a_word()
    {
        var (host, scripted, claims) = await PaidWhileDownAsync(invoices: 3);
        await using var _ = host;
        using var stopping = new CancellationTokenSource();
        // The claims are read and the first invoice is dealt with, which takes a look at the store's
        // settings: what is kept of them in memory is a minute old. The server is told to stop while the
        // second one is.
        scripted.Script(attempt =>
        {
            if (attempt == 4)
                stopping.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReconcileTask(host).ExecuteAsync(stopping.Token));

        // The third invoice was not begun, and a server that stops has nothing to report.
        Assert.Equal(4, scripted.Attempts);
        scripted.Clear();
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
        var planned = new List<DateTimeOffset>();
        foreach (var claim in claims)
            planned.Add(await ReleaseAtAsync(host, claim));
        Assert.Equal(1, planned.Count(p => p == host.Now.AddMinutes(2)));
        Assert.Equal(2, planned.Count(p => p == claims[0].ReleaseAt));
    }

    [Fact]
    public async Task A_server_that_is_stopped_while_the_start_up_check_only_writes_about_invoices_ends_it_before_the_next_invoice()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 2; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, $"inv-{i}"));
            lookup.Unreadable.Add($"inv-{i}");
        }
        host.Advance(TimeSpan.FromMinutes(1));
        using var stopping = new CancellationTokenSource();
        // An invoice that cannot be read costs the check a line in the log and no call. The server is told
        // to stop right after the line about the first one.
        host.Logs.Written = written =>
        {
            if (written.Level == LogLevel.Error)
                stopping.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReconcileTask(host).ExecuteAsync(stopping.Token));

        // The second invoice was not begun: nothing is written about it, and nothing about the stop.
        host.Logs.Written = null;
        var line = Assert.Single(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
        Assert.Equal(typeof(ReservationReconciler).FullName, line.Category);
        // Whichever of the two the check came to first.
        Assert.Contains(line.Message, claims.Select(c => $"Invoice {c.InvoiceId}: BTCPay Server could not be asked about it at start-up, so its claims stay as they are"));
        foreach (var claim in claims)
        {
            var row = (await host.Reservations.GetAsync(claim.Id))!;
            Assert.Equal((true, claim.ReleaseAt), (row.Active, row.ReleaseAt));
        }
    }

    // ---- The releaser ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_run_of_the_releaser_that_cannot_read_the_invoices_is_logged_and_the_next_run_makes_up_for_it()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.SetStage("inv-1", InvoiceStage.Expired);
        host.Time.Now = claim.ReleaseAt;

        lookup.Down = true;
        await host.Releaser.Do(Cancel);

        var error = Assert.Single(host.Logs.Of<ReservationReleaser>());
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.StartsWith($"Invoice inv-1: BTCPay Server could not be asked about it, so its claim on account {claim.AccountId} for USDT is kept for now.", error.Message);
        Assert.Contains(FaultyInvoiceLookup.DownError, error.Exception);
        // Without knowing what became of the invoice nothing is given back.
        Assert.True((await host.Reservations.GetAsync(claim.Id))!.Active);

        lookup.Down = false;
        await host.Releaser.Do(Cancel);

        Assert.False((await host.Reservations.GetAsync(claim.Id))!.Active);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_releaser_that_fails_run_after_run_says_so_once_and_again_after_an_hour()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.SetStage("inv-1", InvoiceStage.Expired);
        host.Time.Now = claim.ReleaseAt;
        flaky.FailNext = int.MaxValue;

        // An hour of runs, fifteen seconds apart, none of which can read what is due.
        var runs = (int)(FaultLog.RemindAfter / ReservationReleaser.Interval);
        for (var i = 0; i < runs; i++)
        {
            await host.Releaser.Do(Cancel);
            host.Advance(ReservationReleaser.Interval);
        }
        Assert.Equal(int.MaxValue - runs, flaky.FailNext);
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>());
        Assert.Equal((LogLevel.Error, ReleaseFailed), (error.Level, error.Message));
        Assert.Contains(DatabaseDown, error.Exception);

        await host.Releaser.Do(Cancel);
        Assert.Equal(2, host.Logs.Of<ReservationReleaser>().Count(l => l.Message == ReleaseFailed));

        // The database is back: the claim is given back, and the log says that the fault is over.
        flaky.FailNext = 0;
        await host.Releaser.Do(Cancel);
        Assert.False((await host.Reservations.GetAsync(claim.Id))!.Active);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Information && l.Message == "Releasing due reservations works again");
        await host.Releaser.Do(Cancel);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Message == "Releasing due reservations works again");

        // A fault that comes back is news at once.
        flaky.FailNext = 1;
        await host.Releaser.Do(Cancel);
        Assert.Equal(3, host.Logs.Of<ReservationReleaser>().Count(l => l.Message == ReleaseFailed));
    }

    [Fact]
    public async Task A_claim_that_cannot_be_given_back_does_not_hold_up_the_others()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 3; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
            host.Advance(TimeSpan.FromSeconds(1));
        }
        host.Time.Now = claims[2].ReleaseAt;
        // Reading what is due and giving the first claim back work, then the database fails once.
        (flaky.LetThrough, flaky.FailNext) = (2, 1);

        await host.Releaser.Do(Cancel);

        Assert.Equal(0, flaky.FailNext);
        Assert.False((await host.Reservations.GetAsync(claims[0].Id))!.Active);
        Assert.True((await host.Reservations.GetAsync(claims[1].Id))!.Active);
        // The claim after the one that failed was given back in the same run.
        Assert.False((await host.Reservations.GetAsync(claims[2].Id))!.Active);
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.Equal($"Invoice inv-2: its claim on account {claims[1].AccountId} for USDT could not be given back or moved, so it stays as it is for now. " +
                     "It is tried again with every run and logged again after an hour if it lasts.", error.Message);
        Assert.Contains(DatabaseDown, error.Exception);

        await host.Releaser.Do(Cancel);

        Assert.False((await host.Reservations.GetAsync(claims[1].Id))!.Active);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
    }

    /// <summary>A host whose database the test scripts, with claims of expired invoices that are all due, oldest first.</summary>
    private async Task<(TestHost Host, ScriptedDatabase Database, List<ReservationData> Claims)> DueAsync(int claims)
    {
        var scripted = new ScriptedDatabase(database.Factory);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        var made = new List<ReservationData>();
        for (var i = 1; i <= claims; i++)
        {
            await host.AddAccountAsync(Store);
            made.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
            host.Advance(TimeSpan.FromSeconds(1));
        }
        host.Time.Now = made[^1].ReleaseAt;
        return (host, scripted, made);
    }

    [Fact]
    public async Task A_call_that_gives_up_by_itself_is_a_failed_run_or_claim_and_not_the_server_stopping()
    {
        var (host, scripted, claims) = await DueAsync(claims: 3);
        await using var _ = host;

        // Reading what is due takes too long and is given up.
        scripted.Script(attempt =>
        {
            if (attempt == 1)
                throw GaveUp();
        });
        await host.Releaser.Do(Cancel);

        var failed = Assert.Single(host.Logs.Of<ReservationReleaser>());
        Assert.Equal((LogLevel.Error, ReleaseFailed), (failed.Level, failed.Message));
        Assert.Contains(GaveUpByItself, failed.Exception);

        // In the next run giving the second claim back does. The run goes on to the third.
        scripted.Script(attempt =>
        {
            if (attempt == 3)
                throw GaveUp();
        });
        await host.Releaser.Do(Cancel);
        scripted.Clear();

        Assert.False((await host.Reservations.GetAsync(claims[0].Id))!.Active);
        Assert.True((await host.Reservations.GetAsync(claims[1].Id))!.Active);
        Assert.False((await host.Reservations.GetAsync(claims[2].Id))!.Active);
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error && l.Message != ReleaseFailed);
        Assert.StartsWith($"Invoice inv-2: its claim on account {claims[1].AccountId} for USDT could not be given back or moved", error.Message);
        Assert.Contains(GaveUpByItself, error.Exception);
    }

    [Fact]
    public async Task A_server_that_is_stopped_in_the_middle_of_a_run_ends_the_run_without_a_word()
    {
        var (host, scripted, claims) = await DueAsync(claims: 3);
        await using var _ = host;
        using var stopping = new CancellationTokenSource();
        // What is due is read and the first claim is given back. The server is told to stop while the
        // second one is.
        scripted.Script(attempt =>
        {
            if (attempt == 3)
                stopping.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Releaser.Do(stopping.Token));

        // The third claim was not begun, and a server that stops has nothing to report.
        Assert.Equal(3, scripted.Attempts);
        scripted.Clear();
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
        Assert.False((await host.Reservations.GetAsync(claims[0].Id))!.Active);
        Assert.True((await host.Reservations.GetAsync(claims[1].Id))!.Active);
        Assert.True((await host.Reservations.GetAsync(claims[2].Id))!.Active);

        // Nothing is remembered as a fault: the next start gives both back and only says that.
        Assert.Equal(2, await host.Fork().Releaser.RunAsync(Cancel));
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_server_that_is_stopped_while_claims_are_only_kept_ends_the_run_before_the_next_claim()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 2; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, $"inv-{i}"));
            lookup.Unreadable.Add($"inv-{i}");
            host.Advance(TimeSpan.FromSeconds(1));
        }
        host.Time.Now = claims[^1].ReleaseAt;
        using var stopping = new CancellationTokenSource();
        // A claim whose invoice cannot be read is kept: that costs the run a line in the log and no call.
        // The server is told to stop right after the line about the first one.
        host.Logs.Written = written =>
        {
            if (written.Level == LogLevel.Error)
                stopping.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Releaser.Do(stopping.Token));

        // The second claim was not begun: nothing is written about it, and nothing about the stop.
        host.Logs.Written = null;
        var line = Assert.Single(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
        Assert.Equal(typeof(ReservationReleaser).FullName, line.Category);
        Assert.StartsWith($"Invoice inv-1: BTCPay Server could not be asked about it, so its claim on account {claims[0].AccountId} for USDT is kept for now.", line.Message);
        foreach (var claim in claims)
            Assert.True((await host.Reservations.GetAsync(claim.Id))!.Active);
    }

    [Fact]
    public async Task A_claim_that_can_never_be_given_back_is_tried_in_every_run_and_logged_once_an_hour()
    {
        await using var host = await TestHost.CreateAsync(database);
        for (var i = 0; i < 3; i++)
            await host.AddAccountAsync(Store);
        // The oldest claim is the one that fails: every run meets it first.
        var stuck = await host.ReserveAsync(Store, "inv-stuck");
        host.Advance(TimeSpan.FromSeconds(1));
        var other = await host.ReserveAsync(Store, "inv-other");
        host.SetStage("inv-stuck", InvoiceStage.Expired);
        host.SetStage("inv-other", InvoiceStage.Expired);
        host.Time.Now = other.ReleaseAt;

        await using (await database.RefuseUpdatesAsync("Reservations", $"NEW.\"Id\" = '{stuck.Id}'"))
        {
            Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

            Assert.True((await host.Reservations.GetAsync(stuck.Id))!.Active);
            Assert.False((await host.Reservations.GetAsync(other.Id))!.Active);
            var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
            Assert.StartsWith($"Invoice inv-stuck: its claim on account {stuck.AccountId} for USDT could not be given back or moved", error.Message);
            Assert.Contains("The test refuses this row.", error.Exception);

            // Claims that become due later are given back as always, and the log stays quiet about the one that is stuck.
            var later = await host.ReserveAsync(Store, "inv-later");
            host.SetStage("inv-later", InvoiceStage.Expired);
            host.Time.Now = later.ReleaseAt;
            Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
            Assert.False((await host.Reservations.GetAsync(later.Id))!.Active);
            host.Advance(FaultLog.RemindAfter - (later.ReleaseAt - other.ReleaseAt) - TimeSpan.FromSeconds(1));
            Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
            Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);

            host.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
            Assert.Equal(2, host.Logs.Of<ReservationReleaser>().Count(l => l.Level == LogLevel.Error));
        }

        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await host.Reservations.GetAsync(stuck.Id))!.Active);
    }

    [Fact]
    public async Task The_claim_of_an_invoice_that_cannot_be_read_is_kept_and_the_others_are_given_back()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        for (var i = 0; i < 4; i++)
            await host.AddAccountAsync(Store);
        var broken = await host.ReserveAsync(Store, "inv-broken");
        var gone = await host.ReserveAsync(Store, "inv-gone");
        var expired = await host.ReserveAsync(Store, "inv-expired");
        var moved = await host.ReserveAsync(Store, "inv-moved");
        host.Time.Now = broken.ReleaseAt;
        host.SetStage("inv-expired", InvoiceStage.Expired);
        host.Invoices.Remove("inv-gone");
        var movedTo = host.Now.AddMinutes(30);
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { ExpiresAt = movedTo });
        // Not known to the pretend server either: an invoice that cannot be read must not pass for one that is gone.
        host.Invoices.Remove("inv-broken");
        lookup.Unreadable.Add("inv-broken");

        Assert.Equal(2, await host.Releaser.RunAsync(Cancel));

        var kept = (await host.Reservations.GetAsync(broken.Id))!;
        Assert.Equal((true, broken.ReleaseAt), (kept.Active, kept.ReleaseAt));
        Assert.False((await host.Reservations.GetAsync(gone.Id))!.Active);
        Assert.False((await host.Reservations.GetAsync(expired.Id))!.Active);
        var postponed = (await host.Reservations.GetAsync(moved.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(10)), (postponed.Active, postponed.ReleaseAt));
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.Equal($"Invoice inv-broken: BTCPay Server could not be asked about it, so its claim on account {broken.AccountId} for USDT is kept for now. " +
                     "It is tried again with every run and logged again after an hour if it lasts.", error.Message);
        Assert.Contains("Invoice inv-broken cannot be read.", error.Exception);
        // That line says why the invoices were not answered for at once; nothing is added to it.
        Assert.DoesNotContain(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);

        // The next runs ask again and stay quiet. Once the invoice can be read, what is right for it is done.
        host.Advance(ReservationReleaser.Interval);
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        lookup.Unreadable.Clear();
        host.Advance(ReservationReleaser.Interval);
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await host.Reservations.GetAsync(broken.Id))!.Active);
    }

    private const string AskedAlone = "BTCPay Server could not be asked about {0} invoice(s) at once, so each of them was asked about alone. " +
                                      "It is tried again with every run and logged again after an hour if it lasts.";
    private const string AskedAtOnceAgain = "BTCPay Server can be asked about invoices at once again";

    [Fact]
    public async Task A_question_about_invoices_at_once_that_fails_is_logged_although_each_invoice_alone_was_answered_for()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        for (var i = 0; i < 2; i++)
            await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        var second = await host.ReserveAsync(Store, "inv-2");
        host.SetStage("inv-1", InvoiceStage.Expired);
        host.SetStage("inv-2", InvoiceStage.Expired);
        host.Time.Now = second.ReleaseAt;
        lookup.AtOnceDown = true;

        await host.Releaser.Do(Cancel);

        // Nothing is held up by it: each invoice alone was answered for, and both claims are given back.
        Assert.False((await host.Reservations.GetAsync(first.Id))!.Active);
        Assert.False((await host.Reservations.GetAsync(second.Id))!.Active);
        Assert.DoesNotContain(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        // But a question that fails is not passed over in silence: it costs a question for every claim in
        // every run, and whoever runs the server has to be able to find out why.
        var warning = Assert.Single(Warnings());
        Assert.Equal(string.Format(AskedAlone, 2), warning.Message);
        Assert.Contains(FaultyInvoiceLookup.AtOnceError, warning.Exception);
        var since = host.Now;

        // It still fails in a later run within the hour: nothing is said again.
        var third = await DueAsync("inv-3");
        Assert.True(host.Now - since < FaultLog.RemindAfter);
        await host.Releaser.Do(Cancel);
        Assert.False((await host.Reservations.GetAsync(third.Id))!.Active);
        Assert.Single(Warnings());

        // After an hour it is said again.
        await DueAsync("inv-4");
        if (host.Now - since < FaultLog.RemindAfter)
            host.Time.Now = since + FaultLog.RemindAfter;
        await host.Releaser.Do(Cancel);
        Assert.Equal([string.Format(AskedAlone, 2), string.Format(AskedAlone, 1)], Warnings().Select(l => l.Message));

        // The question is answered again: that is said once.
        lookup.AtOnceDown = false;
        await DueAsync("inv-5");
        await host.Releaser.Do(Cancel);
        await DueAsync("inv-6");
        await host.Releaser.Do(Cancel);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Information && l.Message == AskedAtOnceAgain);
        Assert.Equal(2, Warnings().Length);

        // And when it fails again, that is news at once.
        lookup.AtOnceDown = true;
        var last = await DueAsync("inv-7");
        await host.Releaser.Do(Cancel);
        Assert.Equal(3, Warnings().Length);
        Assert.False((await host.Reservations.GetAsync(last.Id))!.Active);

        LogLine[] Warnings() => host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Warning).ToArray();

        async Task<ReservationData> DueAsync(string invoiceId)
        {
            var claim = await host.ReserveAsync(Store, invoiceId);
            host.SetStage(invoiceId, InvoiceStage.Expired);
            host.Time.Now = claim.ReleaseAt;
            return claim;
        }
    }

    [Fact]
    public async Task At_start_up_a_question_about_invoices_at_once_that_fails_is_logged_although_each_invoice_alone_was_answered_for()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        for (var i = 0; i < 2; i++)
            await host.AddAccountAsync(Store);
        var paid = await host.ReserveAsync(Store, "inv-paid");
        var open = await host.ReserveAsync(Store, "inv-open");
        host.Advance(TimeSpan.FromMinutes(1));
        host.SetStage("inv-paid", InvoiceStage.Paid);
        lookup.AtOnceDown = true;

        Assert.Equal(1, await host.Reconciler.RunAsync(Cancel));

        // The check did its work with what each invoice alone answered.
        Assert.True((await host.Reservations.GetAsync(paid.Id))!.ReleaseAt < paid.ReleaseAt);
        Assert.Equal(open.ReleaseAt, (await host.Reservations.GetAsync(open.Id))!.ReleaseAt);
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level == LogLevel.Error);
        var warning = Assert.Single(host.Logs.Of<ReservationReconciler>(), l => l.Level == LogLevel.Warning);
        Assert.Equal("BTCPay Server could not be asked about 2 invoice(s) at once at start-up, so each of them was asked about alone", warning.Message);
        Assert.Contains(FaultyInvoiceLookup.AtOnceError, warning.Exception);
    }

    [Fact]
    public async Task Only_the_invoices_that_were_asked_about_together_with_one_that_cannot_be_read_are_asked_about_alone()
    {
        var existing = new FakeInvoiceLookup();
        var lookup = new FaultyInvoiceLookup(existing);
        var size = InvoiceAnswers.AtOnce;
        // More invoices than two questions take. Every other one exists.
        var ids = Enumerable.Range(0, 2 * size + 50).Select(i => "inv-" + i).ToArray();
        for (var i = 0; i < ids.Length; i += 2)
            existing.Set(ids[i], Store, InvoiceStage.Open, DateTimeOffset.UnixEpoch);
        // One of them, in the second question, cannot be read.
        var broken = ids[size + 8];
        lookup.Unreadable.Add(broken);

        var answers = await InvoiceAnswers.AskAsync(lookup, ids, Cancel);

        // What exists is known, what cannot be read is named, and what does not exist is neither.
        Assert.Equal(ids.Where((id, i) => i % 2 == 0 && id != broken).Order(), answers.Known.Keys.Order());
        var unreadable = Assert.Single(answers.Unreadable);
        Assert.Equal((broken, $"Invoice {broken} cannot be read."), (unreadable.Key, unreadable.Value.Message));
        // Three questions at once. Only the second failed, and only its invoices were asked about alone:
        // the answers of the first are not thrown away, and the third is asked as if nothing had happened.
        var asked = lookup.Asked;
        Assert.Equal([size, size, 50], asked.Where(q => q.AtOnce).Select(q => q.InvoiceIds.Count));
        Assert.Equal(ids[size..(2 * size)], asked.Where(q => !q.AtOnce).Select(q => q.InvoiceIds.Single()));
        Assert.Equal(ids[size..(2 * size)], asked.Skip(2).Take(size).Select(q => q.InvoiceIds.Single()));
        Assert.Equal(size, answers.AskedAlone);
        Assert.Equal($"Invoice {broken} cannot be read.", answers.AtOnceFailure?.Message);
    }

    [Fact]
    public async Task Invoices_that_all_answer_at_once_are_not_asked_about_alone()
    {
        var existing = new FakeInvoiceLookup();
        var lookup = new FaultyInvoiceLookup(existing);
        existing.Set("inv-1", Store, InvoiceStage.Open, DateTimeOffset.UnixEpoch);

        var answers = await InvoiceAnswers.AskAsync(lookup, ["inv-1", "inv-2"], Cancel);

        Assert.Equal("inv-1", Assert.Single(answers.Known).Key);
        Assert.Empty(answers.Unreadable);
        Assert.Equal((0, (Exception?)null), (answers.AskedAlone, answers.AtOnceFailure));
        Assert.True(Assert.Single(lookup.Asked).AtOnce);
        // Nothing to ask about is no question at all.
        Assert.Empty((await InvoiceAnswers.AskAsync(lookup, [], Cancel)).Known);
        Assert.Single(lookup.Asked);
    }

    [Fact]
    public async Task A_server_that_is_stopped_while_invoices_are_asked_about_alone_asks_no_further()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 3; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
            // Due one after the other: what is due for longest is dealt with first.
            host.Advance(TimeSpan.FromSeconds(1));
        }
        host.Time.Now = claims[^1].ReleaseAt;
        lookup.AtOnceDown = true;
        // The server is told to stop while the second invoice is asked about. BTCPay Server's repository
        // takes no token for a single invoice, so that question still ends by itself.
        using var stop = new CancellationTokenSource();
        lookup.Before = question =>
        {
            if (!question.AtOnce && lookup.Asked.Count(q => !q.AtOnce) == 2)
                stop.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Releaser.Do(stop.Token));

        // The third invoice was not asked about any more, nothing was given back and nothing was logged.
        Assert.Equal(["inv-1", "inv-2"], lookup.Asked.Where(q => !q.AtOnce).Select(q => q.InvoiceIds.Single()));
        Assert.All(claims, claim => Assert.True(host.Reservations.GetAsync(claim.Id).Result!.Active));
        Assert.Empty(host.Logs.Of<ReservationReleaser>());
    }

    [Fact]
    public async Task A_claim_whose_release_cannot_be_moved_does_not_hold_up_the_others()
    {
        var scripted = new ScriptedDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        for (var i = 0; i < 2; i++)
            await host.AddAccountAsync(Store);
        // The older claim belongs to an invoice whose expiry was moved, so the releaser has to move its
        // release: it reads the store's grace time and then writes the new time.
        var moved = await host.ReserveAsync(Store, "inv-moved");
        host.Advance(TimeSpan.FromSeconds(1));
        var expired = await host.ReserveAsync(Store, "inv-expired");
        host.SetStage("inv-expired", InvoiceStage.Expired);
        host.Time.Now = expired.ReleaseAt;
        var movedTo = host.Now.AddMinutes(30);
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { ExpiresAt = movedTo });
        // A server that has just started does not have the store's settings in memory.
        host.Settings.Invalidate(Store);

        // The read of what is due works. The read of the settings does not.
        scripted.Script(attempt =>
        {
            if (attempt == 2)
                throw new InvalidOperationException(DatabaseDown);
        });
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

        Assert.Equal(3, scripted.Attempts);
        Assert.False((await host.Reservations.GetAsync(expired.Id))!.Active);
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.Equal($"Invoice inv-moved: its claim on account {moved.AccountId} for USDT could not be given back or moved, so it stays as it is for now. " +
                     "It is tried again with every run and logged again after an hour if it lasts.", error.Message);
        Assert.Contains(DatabaseDown, error.Exception);

        // In the next run the settings are read, and writing the new time fails. The claim is as it was,
        // and the log has already said what there is to say.
        scripted.Script(attempt =>
        {
            if (attempt == 3)
                throw new InvalidOperationException(DatabaseDown);
        });
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));

        Assert.Equal(3, scripted.Attempts);
        scripted.Clear();
        var kept = (await host.Reservations.GetAsync(moved.Id))!;
        Assert.Equal((true, moved.ReleaseAt), (kept.Active, kept.ReleaseAt));
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);

        // Once the database answers, the release is moved to the invoice's new expiry and the grace time.
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        var postponed = (await host.Reservations.GetAsync(moved.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(10)), (postponed.Active, postponed.ReleaseAt));
    }

    [Fact]
    public async Task Two_server_processes_that_release_the_same_claims_at_once_give_each_back_once()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 3; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
        }
        host.Time.Now = claims[^1].ReleaseAt;
        var other = host.Fork();
        // Both processes have read the same due claims before either of them gives one back: each asks
        // about the invoices only when the other one has arrived at that question as well.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        lookup.Before = async _ =>
        {
            if (Interlocked.Increment(ref arrived) == 2)
                both.SetResult();
            await both.Task.WaitAsync(Patience, Cancel);
        };

        var released = await Task.WhenAll(host.Releaser.RunAsync(Cancel), other.Releaser.RunAsync(Cancel));

        // Whoever was first with a claim gave it back. The other one found it given back, and neither
        // counts it twice, says it twice or takes it for a failure.
        Assert.Equal(2, arrived);
        Assert.Equal(3, released.Sum());
        var rows = await host.AllReservationsAsync();
        Assert.All(rows, r => Assert.Equal((false, (DateTimeOffset?)host.Now), (r.Active, r.ReleasedAt)));
        var lines = host.Logs.Of<ReservationReleaser>();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal(LogLevel.Information, l.Level));
        Assert.Equal(claims.Select(c => c.InvoiceId).Order(), lines.Select(l => l.Arguments[0]).Order());
    }

    /// <summary>The line the releaser writes when it gives back the claim of an invoice it could never ask about.</summary>
    private static string GivenBackUnread(ReservationData claim) =>
        $"Invoice {claim.InvoiceId}: BTCPay Server could still not be asked about it, and a late payment has not counted for it since " +
        $"{claim.LateUntil.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z, so its claim on account {claim.AccountId} for {claim.Asset} was given back";

    [Fact]
    public async Task The_claim_of_an_invoice_that_can_never_be_read_is_given_back_when_no_late_payment_counts_for_it_any_more()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var account = await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-broken");
        // Not known to the pretend server either: an invoice that cannot be read must not pass for one that is gone.
        host.Invoices.Remove("inv-broken");
        lookup.Unreadable.Add("inv-broken");

        // A payment that arrives at the last moment BTCPay Server watches the invoice still counts for it,
        // so until then the claim stays, the account is kept from other invoices and is read for this one.
        host.Time.Now = claim.LateUntil;
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        var kept = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, claim.ReleaseAt), (kept.Active, kept.ReleaseAt));
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-next"))).Outcome);
        Assert.Equal(account.AccountKey, Assert.Single(await host.Watcher.LoadTargetsAsync(Cancel)).AccountKey);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.DoesNotContain(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);

        // A moment later nothing is credited to the invoice by the late rule any more, whatever became of it.
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

        var released = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((false, (DateTimeOffset?)host.Now), (released.Active, released.ReleasedAt));
        var warning = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);
        Assert.Equal(GivenBackUnread(claim), warning.Message);
        Assert.Contains("Invoice inv-broken cannot be read.", warning.Exception);
        // Said once, as a warning: not also as a claim that was given back in the ordinary way, or as a new fault.
        Assert.DoesNotContain(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Information);
        Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        // The account is no longer read for the old claim, and other invoices can use it again.
        Assert.Empty(await host.Watcher.LoadTargetsAsync(Cancel));
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        Assert.Equal(ReserveOutcome.Reserved, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-next"))).Outcome);
    }

    [Fact]
    public async Task A_deposit_that_comes_after_such_a_claim_was_given_back_is_left_for_a_person_to_decide()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var account = await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-broken");
        host.Invoices.Remove("inv-broken");
        lookup.Unreadable.Add("inv-broken");
        host.Time.Now = claim.LateUntil.AddSeconds(1);
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

        // Somebody pays to the address half a minute later. Nobody holds it, and the account is no longer
        // read for the invoice that held it last.
        host.Advance(TimeSpan.FromSeconds(30));
        account.Exchange.Put(host.Deposit("dep-after", 40m));
        // The next invoice gets the same account, long enough afterwards that the clocks cannot be blamed.
        // Claiming it reads what is already on its way to the address before the new claim starts, and that
        // is where this deposit is found: no invoice that is open or still watched stands beside it.
        host.Advance(DepositAttributor.ClockSkew + TimeSpan.FromMinutes(1));
        var next = await host.ReserveAsync(Store, "inv-next");
        Assert.Equal(claim.Address, next.Address);
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        var deposit = await host.DepositAsync("dep-after");
        Assert.Equal((AttributionKind.Unmatched, (string?)null), (deposit.Attribution, deposit.InvoiceId));
        Assert.Equal("No invoice that is open or still watched has used this account for this asset.", deposit.Reason);
        Assert.Empty(host.Payments.Added);

        // What is paid from here on belongs to the invoice that holds the address now, as after any release.
        account.Exchange.Put(host.Deposit("dep-next", 100m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        Assert.Equal("inv-next", (await host.DepositAsync("dep-next")).InvoiceId);
        Assert.Equal("inv-next", Assert.Single(host.Payments.Added).InvoiceId);
    }

    /// <summary>
    /// A claim whose invoice had its expiry moved far past the end of the monitoring time the claim was made
    /// with, after the run at its first due time: the release is planned by the new expiry.
    /// </summary>
    private async Task<(ReservationData Claim, DateTimeOffset WatchedUntil)> MovedPastItsLateTimeAsync(TestHost host, string invoiceId)
    {
        var claim = await host.ReserveAsync(Store, invoiceId);
        var movedTo = claim.LateUntil.AddDays(1);
        // BTCPay Server moves the end of its monitoring time together with the expiry.
        var watchedUntil = movedTo.AddHours(1);
        host.Invoices.Set((await host.Invoices.GetAsync(invoiceId))! with { ExpiresAt = movedTo, MonitoringUntil = watchedUntil });
        host.Time.Now = claim.ReleaseAt;
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        var moved = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(10)), (moved.Active, moved.ReleaseAt));
        return (moved, watchedUntil);
    }

    [Fact]
    public async Task The_late_time_of_a_claim_moves_with_its_release_when_the_expiry_of_its_invoice_was_moved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var (claim, watchedUntil) = await MovedPastItsLateTimeAsync(host, "inv-moved");
        Assert.Equal(watchedUntil, claim.LateUntil);

        // The invoice expires unpaid at its new time and the claim is given back in the ordinary way.
        host.Time.Now = claim.ReleaseAt;
        host.SetStage("inv-moved", InvoiceStage.Expired);
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

        // BTCPay Server still watches the invoice, long after the time it was first going to: the account
        // is still read for it, and what is paid to the address now is a late payment of this invoice.
        host.Advance(TimeSpan.FromMinutes(20));
        Assert.True(host.Now < watchedUntil);
        var target = Assert.Single(await host.Watcher.LoadTargetsAsync(Cancel));
        Assert.Equal((account.AccountKey, false), (target.AccountKey, target.Waiting));
        account.Exchange.Put(host.Deposit("dep-late", 100m));
        await host.WatchAsync();

        var deposit = await host.DepositAsync("dep-late");
        Assert.Equal((AttributionKind.Late, (string?)"inv-moved"), (deposit.Attribution, deposit.InvoiceId));
        Assert.Equal("inv-moved", Assert.Single(host.Payments.Added).InvoiceId);

        // The account is left alone once BTCPay Server has stopped watching the invoice.
        host.Time.Now = watchedUntil;
        Assert.Empty(await host.Watcher.LoadTargetsAsync(Cancel));
    }

    [Fact]
    public async Task A_claim_whose_invoice_was_moved_is_not_given_back_unread_while_BTCPay_Server_still_watches_the_invoice()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        await host.AddAccountAsync(Store);
        var (claim, watchedUntil) = await MovedPastItsLateTimeAsync(host, "inv-moved");

        // At the new due time BTCPay Server cannot be asked about the invoice. The late time the claim was
        // made with is long over, but a payment still counts for the invoice, so the claim has to stay.
        lookup.Unreadable.Add("inv-moved");
        host.Time.Now = claim.ReleaseAt;
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        host.Time.Now = watchedUntil;
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));

        var kept = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, claim.ReleaseAt, watchedUntil), (kept.Active, kept.ReleaseAt, kept.LateUntil));
        var error = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.StartsWith($"Invoice inv-moved: BTCPay Server could not be asked about it, so its claim on account {claim.AccountId} for USDT is kept for now.", error.Message);
        Assert.DoesNotContain(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);

        // Only when BTCPay Server has stopped watching it is the claim given back unread, and the line that
        // says so names the time that really ended.
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));
        Assert.False((await host.Reservations.GetAsync(claim.Id))!.Active);
        var warning = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Warning);
        Assert.Equal(GivenBackUnread(kept), warning.Message);
    }

    [Fact]
    public async Task A_claim_another_process_has_just_moved_is_not_given_back_unread()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-moved");
        // The server was down past the claim's late time. Meanwhile the expiry of its invoice was moved.
        host.Time.Now = claim.LateUntil.AddMinutes(1);
        var movedTo = host.Now.AddHours(1);
        var watchedUntil = movedTo.AddHours(1);
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { ExpiresAt = movedTo, MonitoringUntil = watchedUntil });
        // Two processes of the server run at the same moment. Both read the claim as it is. The other one
        // is answered about the invoice and moves the claim; this one is not answered.
        var other = host.Fork();
        lookup.Before = async _ =>
        {
            lookup.Before = null;
            Assert.Equal(0, await other.Releaser.RunAsync(Cancel));
            lookup.Unreadable.Add("inv-moved");
        };

        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));

        // What this process read says that the claim is due and that no late payment counts any more. That
        // is no longer true of the claim, so it stays where the process that was answered put it.
        Assert.Contains("inv-moved", lookup.Unreadable);
        var kept = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(10), watchedUntil, (DateTimeOffset?)null), (kept.Active, kept.ReleaseAt, kept.LateUntil, kept.ReleasedAt));
        Assert.Empty(host.Logs.Of<ReservationReleaser>());
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-next"))).Outcome);
    }

    [Fact]
    public async Task At_start_up_the_claim_of_an_invoice_that_can_never_be_read_is_given_back_by_the_same_rule()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        for (var i = 0; i < 2; i++)
            await host.AddAccountAsync(Store);
        var old = await host.ReserveAsync(Store, "inv-old");
        host.Time.Now = old.LateUntil;
        var recent = await host.ReserveAsync(Store, "inv-recent");
        host.Invoices.Remove("inv-old");
        host.Invoices.Remove("inv-recent");
        lookup.Unreadable.Add("inv-old");
        lookup.Unreadable.Add("inv-recent");
        // The server starts when the late time of the older invoice is over and the release of the newer one is due.
        host.Time.Now = recent.ReleaseAt;
        var restart = host.Fork();

        await ReconcileTask(restart).ExecuteAsync(Cancel);

        var released = (await host.Reservations.GetAsync(old.Id))!;
        Assert.Equal((false, (DateTimeOffset?)host.Now), (released.Active, released.ReleasedAt));
        var kept = (await host.Reservations.GetAsync(recent.Id))!;
        Assert.Equal((true, recent.ReleaseAt), (kept.Active, kept.ReleaseAt));
        var warning = Assert.Single(host.Logs.Lines, l => l.Level == LogLevel.Warning);
        Assert.Equal((typeof(ReservationReleaser).FullName, GivenBackUnread(old)), (warning.Category, warning.Message));
        var keptLine = Assert.Single(host.Logs.Of<ReservationReleaser>(), l => l.Level == LogLevel.Error);
        Assert.StartsWith($"Invoice inv-recent: BTCPay Server could not be asked about it, so its claim on account {recent.AccountId} for USDT is kept for now.", keptLine.Message);
    }

    /// <summary>The claims the releaser's last line lists, in the words of that line.</summary>
    private static string Listed(IEnumerable<LogLine> claims) =>
        string.Join(", ", claims.Select(l => $"invoice {l.Arguments[0]} on account {l.Arguments[1]} for {l.Arguments[2]}"));

    [Fact]
    public async Task A_run_that_cannot_deal_with_many_claims_names_three_and_lists_the_rest()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= 6; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
        }
        host.Time.Now = claims[0].ReleaseAt;
        foreach (var claim in claims.Take(5))
            lookup.Unreadable.Add(claim.InvoiceId);

        Assert.Equal(1, await host.Releaser.RunAsync(Cancel));

        var errors = host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Error).ToArray();
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, errors.Length);
        Assert.Equal(3, errors.Count(e => e.Message.Contains("BTCPay Server could not be asked about it")));
        // The other two are not passed over: they are marked as said for the next hour, so the last line
        // lists them, and what went wrong with each of them is written where it does not bury the cause.
        var quiet = Quiet();
        Assert.Equal(2, quiet.Length);
        Assert.All(quiet, l =>
        {
            Assert.StartsWith($"Invoice {l.Arguments[0]}: BTCPay Server could not be asked about it, so its claim on account {l.Arguments[1]} for USDT is kept for now.", l.Message);
            Assert.Contains($"Invoice {l.Arguments[0]} cannot be read.", l.Exception);
        });
        Assert.Equal(claims.Take(5).Select(c => (c.InvoiceId, c.AccountId)).Order(),
            errors.Take(3).Concat(quiet).Select(l => (l.Arguments[0], l.Arguments[1])).Order());
        Assert.Equal($"2 more claim(s) could not be dealt with in this run and stay as they are for now: {Listed(quiet)}. " +
                     "They are tried again with every run, and what went wrong with each of them is logged at debug level.", errors[^1].Message);
        Assert.Equal(5, (await host.AllReservationsAsync()).Count(r => r.Active));

        // None of the five is news in the next run.
        host.Advance(ReservationReleaser.Interval);
        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, host.Logs.Of<ReservationReleaser>().Count(l => l.Level == LogLevel.Error));
        Assert.Equal(2, Quiet().Length);

        LogLine[] Quiet() => host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Debug).ToArray();
    }

    [Fact]
    public async Task A_run_that_cannot_deal_with_very_many_claims_lists_twenty_and_counts_the_rest()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var _ = host;
        var beyond = ReservationReleaser.MaxFaultNames + 2;
        var claims = new List<ReservationData>();
        for (var i = 1; i <= ReservationReleaser.MaxFaultLines + beyond; i++)
        {
            await host.AddAccountAsync(Store);
            claims.Add(await host.ReserveAsync(Store, "inv-" + i));
            host.SetStage("inv-" + i, InvoiceStage.Expired);
        }
        host.Time.Now = claims[^1].ReleaseAt;
        lookup.Down = true;

        Assert.Equal(0, await host.Releaser.RunAsync(Cancel));

        var errors = host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Error).ToArray();
        Assert.Equal(ReservationReleaser.MaxFaultLines + 1, errors.Length);
        var quiet = host.Logs.Of<ReservationReleaser>().Where(l => l.Level == LogLevel.Debug).ToArray();
        Assert.Equal(beyond, quiet.Length);
        Assert.All(quiet, l => Assert.Contains(FaultyInvoiceLookup.DownError, l.Exception));
        Assert.Equal($"{beyond} more claim(s) could not be dealt with in this run and stay as they are for now: " +
                     $"{Listed(quiet.Take(ReservationReleaser.MaxFaultNames))}, and 2 more. " +
                     "They are tried again with every run, and what went wrong with each of them is logged at debug level.", errors[^1].Message);
    }

    [Fact]
    public async Task One_run_gives_back_what_is_due_keeps_what_an_open_invoice_needs_and_says_what_it_gave_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = new List<TestAccount>();
        for (var i = 0; i < 4; i++)
            accounts.Add(await host.AddAccountAsync(Store));
        var paid = await host.ReserveAsync(Store, "inv-paid");
        var gone = await host.ReserveAsync(Store, "inv-gone");
        var moved = await host.ReserveAsync(Store, "inv-moved");
        // Made later, so its time has not come yet when the others are due.
        host.Advance(TimeSpan.FromMinutes(5));
        var later = await host.ReserveAsync(Store, "inv-later");
        host.Time.Now = paid.ReleaseAt;
        host.SetStage("inv-paid", InvoiceStage.Paid);
        host.Invoices.Remove("inv-gone");
        var movedTo = host.Now.AddMinutes(30);
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { ExpiresAt = movedTo });

        Assert.Equal(2, await host.Releaser.RunAsync(Cancel));

        Assert.False((await host.Reservations.GetAsync(paid.Id))!.Active);
        Assert.False((await host.Reservations.GetAsync(gone.Id))!.Active);
        var kept = (await host.Reservations.GetAsync(moved.Id))!;
        Assert.Equal((true, movedTo.AddMinutes(10)), (kept.Active, kept.ReleaseAt));
        var untouched = (await host.Reservations.GetAsync(later.Id))!;
        Assert.Equal((true, later.ReleaseAt), (untouched.Active, untouched.ReleaseAt));
        var lines = host.Logs.Of<ReservationReleaser>();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.Equal(LogLevel.Information, l.Level));
        Assert.Contains(lines, l => l.Message == $"Invoice inv-paid: the claim on account {paid.AccountId} for USDT was given back");
        Assert.Contains(lines, l => l.Message == $"Invoice inv-gone: the claim on account {gone.AccountId} for USDT was given back");
        // The log names accounts by their id only.
        Assert.All(accounts, a => Assert.DoesNotContain(a.ApiKey, host.Logs.Everything));
    }

    [Fact]
    public void The_releaser_runs_every_fifteen_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), ReservationReleaser.Interval);
    }

    // ---- The loops of the background services ---------------------------------------------------------

    [Fact]
    public async Task A_pass_of_the_deposit_watcher_that_fails_does_not_end_it()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(30));
        account.Exchange.Put(host.Deposit("dep-1", 25m));
        flaky.FailNext = 2;

        await using (await Running.StartAsync(host.Watcher))
        {
            // Asking for a read wakes the loop, so the test does not wait for the watcher's own two seconds.
            await UntilAsync(() =>
            {
                host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
                return host.Payments.Added.Count > 0;
            }, "the deposit is credited");
        }

        Assert.Equal(0, flaky.FailNext);
        Assert.Equal(2, host.Logs.Of<DepositWatcher>().Count(l => l.Level == LogLevel.Error && l.Message == "Looking for deposit reads that are due failed"));
        Assert.All(host.Logs.Of<DepositWatcher>().Where(l => l.Level == LogLevel.Error), l => Assert.Contains(DatabaseDown, l.Exception));
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m), (payment.InvoiceId, payment.Amount));
        Assert.True(host.Watcher.ExecuteTask!.IsCompletedSuccessfully);
    }

    /// <summary>
    /// A deposit that got its invoice while BTCPay Server could not be written, on an account no invoice
    /// waits on any more: no read returns it, and it has no payment.
    /// </summary>
    private static async Task<TestAccount> OwedAsync(TestHost host)
    {
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        account.Exchange.Put(host.Deposit("dep-1", 25m));
        host.Payments.Failure = new InvalidOperationException("BTCPay Server's database is away.");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        host.Payments.Failure = null;
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.Time.Now = reservation.LateUntil.AddHours(1);
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", deposit.InvoiceId);
        Assert.Null(deposit.PaymentId);
        Assert.Empty(host.Payments.Payments);
        return account;
    }

    [Fact]
    public async Task The_running_deposit_watcher_writes_a_payment_that_was_never_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await OwedAsync(host);
        var reads = account.Exchange.DepositQueries.Count;
        var watcher = host.Fork().Watcher;

        await using (await Running.StartAsync(watcher))
            await UntilAsync(() => host.Payments.Payments.Count > 0, "the payment is written");

        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m, RecordedPaymentStatus.Settled), (payment.InvoiceId, payment.Amount, payment.Status));
        Assert.Equal(payment.PaymentId, (await host.DepositAsync("dep-1")).PaymentId);
        Assert.Equal(reads, account.Exchange.DepositQueries.Count);
        Assert.True(watcher.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_look_for_payments_that_were_never_written_that_fails_does_not_end_the_deposit_watcher()
    {
        const string failed = "Looking for deposits whose payment was never written failed";
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var account = await OwedAsync(host);
        // The database answers the look for reads that are due and is away for what comes after it. How
        // often that look opens the database is counted on a watcher that is as new as the one that runs.
        var opened = flaky.Opened;
        Assert.Empty(await host.Fork().Watcher.StartDueReadsAsync(Cancel));
        flaky.LetThrough = flaky.Opened - opened;
        flaky.FailNext = 1;
        var watcher = host.Fork().Watcher;

        await using (await Running.StartAsync(watcher))
        {
            await UntilAsync(() => host.Logs.Of<DepositWatcher>().Any(l => l.Message == failed), "the look fails");
            Assert.Empty(host.Payments.Payments);
            // The next look comes after a short wait, not with every pass of the watcher.
            host.Advance(TimeSpan.FromSeconds(30));
            await UntilAsync(() =>
            {
                watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
                return host.Payments.Payments.Count > 0;
            }, "the payment is written");
        }

        Assert.Equal(0, flaky.FailNext);
        var error = Assert.Single(host.Logs.Of<DepositWatcher>(), l => l.Level == LogLevel.Error);
        Assert.Equal(failed, error.Message);
        Assert.Contains(DatabaseDown, error.Exception);
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.True(watcher.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_pass_of_the_catalogue_refresher_that_fails_does_not_end_it()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky);
            // The refresher waits two minutes before its first pass and five between passes.
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(new ShortWaits(clock));
        });
        host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });
        var account = await host.AddAccountAsync(Store);
        host.Advance(CatalogueRefresher.MaxAge);
        var calls = Volatile.Read(ref account.Exchange.NetworkCalls);
        flaky.FailNext = 2;

        await using (await Running.StartAsync(host.Refresher))
            await UntilAsync(() => Volatile.Read(ref account.Exchange.NetworkCalls) > calls, "the account's assets and networks are read again");

        Assert.Equal(0, flaky.FailNext);
        Assert.Equal(2, host.Logs.Of<CatalogueRefresher>().Count(l =>
            l.Level == LogLevel.Error && l.Message == "Looking for assets and networks that have to be read again failed"));
        Assert.True(host.Refresher.ExecuteTask!.IsCompletedSuccessfully);
    }

    // ---- The hourly check of settlement ---------------------------------------------------------------

    private static async Task<string?> HourlyStampAsync(TestHost host)
    {
        await using var db = await host.Get<IDbContextFactory<ExchangePayDbContext>>().CreateDbContextAsync(Cancel);
        return await db.PluginState.AsNoTracking().Where(s => s.Key == SettlementChecks.HourlyKey).Select(s => s.Value).FirstOrDefaultAsync(Cancel);
    }

    [Fact]
    public async Task The_hourly_check_is_made_when_the_server_starts_and_then_an_hour_after_each_run()
    {
        ShortWaits? waits = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(waits = new ShortWaits(clock));
        });
        var check = host.Get<SettlementHourlyCheck>();
        Assert.Null(await HourlyStampAsync(host));

        await using (await Running.StartAsync(check))
        {
            // The first run needs no wait: it writes down when it began.
            await UntilAsync(async () => await HourlyStampAsync(host) is not null, "the first check is made");
            // Then it waits an hour, run after run. (The runs after the first find that one was made
            // less than fifty minutes ago and leave it at that.)
            await UntilAsync(() => waits!.Asked(SettlementHourlyCheck.Interval) >= 3, "the check comes round again");
            Assert.False(check.ExecuteTask!.IsCompleted);
        }

        Assert.Equal(TimeSpan.FromHours(1), SettlementHourlyCheck.Interval);
        Assert.True(check.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_run_of_the_hourly_check_that_fails_does_not_end_it_and_is_said_once()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky);
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(new ShortWaits(clock));
        });
        var check = host.Get<SettlementHourlyCheck>();
        // Three runs in a row cannot reach the database.
        flaky.FailNext = 3;

        await using (await Running.StartAsync(check))
        {
            await UntilAsync(() => host.Logs.Of<SettlementHourlyCheck>().Any(l => l.Level == LogLevel.Information), "the check works again");
            Assert.False(check.ExecuteTask!.IsCompleted);
        }

        Assert.Equal(0, flaky.FailNext);
        // A fault that lasts is written when it starts, not with every run, and its end is worth a line.
        var error = Assert.Single(host.Logs.Of<SettlementHourlyCheck>(), l => l.Level == LogLevel.Error);
        Assert.Equal("The hourly settlement check failed; it is tried again in an hour", error.Message);
        Assert.Contains(DatabaseDown, error.Exception);
        Assert.Equal("The hourly settlement check works again", Assert.Single(host.Logs.Of<SettlementHourlyCheck>(), l => l.Level == LogLevel.Information).Message);
        Assert.NotNull(await HourlyStampAsync(host));
        Assert.True(check.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_server_that_stops_in_the_middle_of_the_hourly_check_ends_it_without_a_word()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scripted = new ScriptedDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        var check = host.Get<SettlementHourlyCheck>();
        scripted.Clear();
        using var stopping = new CancellationTokenSource();
        // The run is in the middle of its work when the server is told to stop: the database fails under it.
        scripted.Script(_ =>
        {
            paused.TrySetResult();
            stopping.Token.WaitHandle.WaitOne(Patience);
            throw new InvalidOperationException(DatabaseDown);
        });

        await check.StartAsync(CancellationToken.None);
        await paused.Task.WaitAsync(Patience, Cancel);
        var stop = check.StopAsync(CancellationToken.None);
        stopping.Cancel();
        await stop;

        Assert.True(check.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(host.Logs.Of<SettlementHourlyCheck>());
    }

    [Fact]
    public async Task One_run_of_the_hourly_check_by_itself_never_throws()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        var check = host.Get<SettlementHourlyCheck>();
        flaky.FailNext = 1;

        await check.RunAsync(Cancel);
        Assert.Null(await HourlyStampAsync(host));
        await check.RunAsync(Cancel);

        Assert.NotNull(await HourlyStampAsync(host));
        Assert.Equal(["The hourly settlement check failed; it is tried again in an hour", "The hourly settlement check works again"],
            host.Logs.Of<SettlementHourlyCheck>().Select(l => l.Message));
    }

    // ---- The lookups of gift cards --------------------------------------------------------------------

    private const string LookupsFailed = "Looking up gift cards failed; it is tried again in 30 seconds";
    private const string LookupsWorkAgain = "Looking up gift cards works again";

    /// <summary>
    /// A gift card the exchange redeemed without its answer arriving, a minute ago: nobody knows the
    /// outcome, and the first lookup is due.
    /// </summary>
    private static async Task<TestAccount> GiftCardToLookUpAsync(TestHost host)
    {
        var account = await GiftCardScene.AccountAsync(host, Store, GiftCardScene.Listed);
        host.OpenInvoice(Store, "inv-card");
        account.Exchange.GiftCards.Add("CODE-0001-ABCD", "USDT", 25m);
        account.Exchange.GiftCards.AnswerLost = new HttpRequestException("The connection was reset.");
        Assert.Equal(GiftCardOutcome.Unknown, (await host.Get<GiftCardPayments>().EnterAsync(GiftCardScene.Entry("inv-card", GiftCardScene.Listed, "CODE-0001-ABCD"))).Outcome);
        account.Exchange.GiftCards.AnswerLost = null;
        host.Advance(GiftCardPayments.FirstLookup);
        return account;
    }

    private static async Task<bool> GiftCardIsPaidAsync(TestHost host) =>
        (await GiftCardScene.RowAsync(host)).State == BTCPayServer.Plugins.ExchangePay.Data.GiftCardRedemptionState.Redeemed && host.Payments.Added.Count == 1;

    [Fact]
    public async Task Gift_cards_are_looked_up_when_the_server_starts_and_then_thirty_seconds_after_each_run()
    {
        ShortWaits? waits = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(waits = new ShortWaits(clock));
        });
        await GiftCardToLookUpAsync(host);
        var lookups = host.Get<GiftCardLookups>();
        Assert.False(await GiftCardIsPaidAsync(host));

        await using (await Running.StartAsync(lookups))
        {
            // The first run needs no wait: it finds the card redeemed and pays the invoice.
            await UntilAsync(() => GiftCardIsPaidAsync(host), "the first run looks the card up");
            // Then thirty seconds pass from the end of one run to the start of the next.
            await UntilAsync(() => waits!.Asked(GiftCardLookups.Interval) >= 3, "the lookups come round again");
            Assert.False(lookups.ExecuteTask!.IsCompleted);
        }

        Assert.Equal(TimeSpan.FromSeconds(30), GiftCardLookups.Interval);
        Assert.True(lookups.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(host.Logs.Of<GiftCardLookups>());
        Assert.Equal(25m, Assert.Single(host.Payments.Added).Amount);
    }

    [Fact]
    public async Task A_run_of_the_gift_card_lookups_that_fails_does_not_end_them_and_is_said_once()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky);
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(new ShortWaits(clock));
        });
        await GiftCardToLookUpAsync(host);
        var lookups = host.Get<GiftCardLookups>();
        // Three runs in a row cannot reach the database.
        flaky.FailNext = 3;

        await using (await Running.StartAsync(lookups))
        {
            await UntilAsync(() => host.Logs.Of<GiftCardLookups>().Any(l => l.Level == LogLevel.Information), "the lookups work again");
            Assert.False(lookups.ExecuteTask!.IsCompleted);
        }

        Assert.Equal(0, flaky.FailNext);
        // A fault that lasts is written when it starts, not with every run, and its end is worth a line.
        var error = Assert.Single(host.Logs.Of<GiftCardLookups>(), l => l.Level == LogLevel.Error);
        Assert.Equal(LookupsFailed, error.Message);
        Assert.Contains(DatabaseDown, error.Exception);
        Assert.Equal(LookupsWorkAgain, Assert.Single(host.Logs.Of<GiftCardLookups>(), l => l.Level == LogLevel.Information).Message);
        // The run that worked again did what the failed ones could not.
        Assert.True(await GiftCardIsPaidAsync(host));
        Assert.True(lookups.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_server_that_stops_in_the_middle_of_the_gift_card_lookups_ends_them_without_a_word()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scripted = new ScriptedDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(scripted));
        var lookups = host.Get<GiftCardLookups>();
        scripted.Clear();
        using var stopping = new CancellationTokenSource();
        // The run is in the middle of its work when the server is told to stop: the database fails under it.
        scripted.Script(_ =>
        {
            paused.TrySetResult();
            stopping.Token.WaitHandle.WaitOne(Patience);
            throw new InvalidOperationException(DatabaseDown);
        });

        await lookups.StartAsync(CancellationToken.None);
        await paused.Task.WaitAsync(Patience, Cancel);
        var stop = lookups.StopAsync(CancellationToken.None);
        stopping.Cancel();
        await stop;

        Assert.True(lookups.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(host.Logs.Of<GiftCardLookups>());
    }

    [Fact]
    public async Task One_run_of_the_gift_card_lookups_by_itself_never_throws()
    {
        var flaky = new FlakyDatabase(database.Factory);
        await using var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky));
        await GiftCardToLookUpAsync(host);
        var lookups = host.Get<GiftCardLookups>();
        flaky.FailNext = 1;

        await lookups.RunAsync(Cancel);
        Assert.False(await GiftCardIsPaidAsync(host));
        await lookups.RunAsync(Cancel);

        Assert.True(await GiftCardIsPaidAsync(host));
        Assert.Equal([LookupsFailed, LookupsWorkAgain], host.Logs.Of<GiftCardLookups>().Select(l => l.Message));
        // A run with nothing to look up says nothing.
        await lookups.RunAsync(Cancel);
        Assert.Equal(2, host.Logs.Of<GiftCardLookups>().Count);
    }

    // ---- The registration -----------------------------------------------------------------------------

    /// <summary>A service collection the plugin was added to, the way BTCPay Server adds a plugin.</summary>
    private sealed class Server(ServiceCollection services, int firstOwn, CapturedLogs logs) : IAsyncDisposable
    {
        private ServiceProvider? _provider;

        public CapturedLogs Logs => logs;

        /// <summary>What the plugin registered.</summary>
        public IEnumerable<ServiceDescriptor> Own => services.Skip(firstOwn);

        public ServiceProvider Provider => _provider ??= services.BuildServiceProvider();

        public T Get<T>() where T : notnull => Provider.GetRequiredService<T>();

        public async ValueTask DisposeAsync()
        {
            if (_provider is not null)
                await _provider.DisposeAsync();
        }
    }

    /// <param name="settings">The server's start-up configuration.</param>
    /// <param name="before">What the server registered before the plugin.</param>
    /// <param name="pretendExchanges">Off for a look at what a real server gets; nothing may be asked of it then.</param>
    private Server Register(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? before = null,
        TimeProvider? time = null, CapturedLogs? logs = null, bool pretendExchanges = true)
    {
        logs ??= new CapturedLogs();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        // The few services of BTCPay Server the plugin's own services are built on.
        var databaseOptions = Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString });
        services.AddSingleton<IOptions<DatabaseOptions>>(databaseOptions);
        services.AddSingleton(new ApplicationDbContextFactory(databaseOptions, NullLoggerFactory.Instance));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new Logs());
        services.AddSingleton<EventAggregator>();
        services.AddSingleton<InvoiceRepository>();
        services.AddSingleton(provider => new StoreRepository(provider.GetRequiredService<ApplicationDbContextFactory>(),
            new JsonSerializerSettings(), provider.GetRequiredService<EventAggregator>(), null!));
        services.AddSingleton<PaymentMethodHandlerDictionary>();
        services.AddSingleton<PaymentService>();
        services.AddSingleton<RateProviderFactory>();
        services.AddSingleton<RateFetcher>();
        services.AddSingleton<DefaultRulesCollection>();
        // The server's sign-in services register this before any plugin is loaded.
        services.AddHttpContextAccessor();
        if (time is not null)
            services.AddSingleton(time);
        if (pretendExchanges)
        {
            services.AddSingleton<IExchangeClientFactory>(new FakeExchangeClientFactory());
            services.AddSingleton<IPushClientFactory>(new FakePushClientFactory());
        }
        before?.Invoke(services);
        var firstOwn = services.Count;
        var bootstrap = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build())
            .BuildServiceProvider();

        new ExchangePayPlugin().Execute(new PluginServiceCollection(services, bootstrap));

        return new Server(services, firstOwn, logs);
    }

    [Fact]
    public async Task The_plugin_registers_its_background_work()
    {
        await using var server = Register();
        var provider = server.Provider;

        // Eight services that run for as long as the server does, each the one instance everything else talks to.
        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Equal([typeof(DepositWatcher), typeof(PushHub), typeof(CatalogueRefresher), typeof(InvoiceEventListener), typeof(SettlementWorker),
                typeof(SettlementHourlyCheck), typeof(PayoutOffers), typeof(GiftCardLookups)],
            hosted.Select(s => s.GetType()));
        Assert.Same(server.Get<DepositWatcher>(), hosted[0]);
        Assert.Same(server.Get<PushHub>(), hosted[1]);
        Assert.Same(server.Get<CatalogueRefresher>(), hosted[2]);
        Assert.Same(server.Get<InvoiceEventListener>(), hosted[3]);
        Assert.Same(server.Get<SettlementWorker>(), hosted[4]);
        Assert.Same(server.Get<SettlementHourlyCheck>(), hosted[5]);
        Assert.Same(server.Get<PayoutOffers>(), hosted[6]);
        Assert.Same(server.Get<GiftCardLookups>(), hosted[7]);
        Assert.Equal(8, server.Own.Count(d => d.ServiceType == typeof(IHostedService)));

        // The releaser and the settlement ledger's sweep, run by BTCPay Server's own launcher of periodic tasks.
        // Both only talk to the database.
        var scheduled = provider.GetServices<ScheduledTask>().ToList();
        Assert.Equal(
            [(typeof(ReservationReleaser), TimeSpan.FromSeconds(15)), (typeof(SettlementSweep), TimeSpan.FromMinutes(5))],
            scheduled.Select(s => (s.PeriodicTaskType, s.Every)));
        Assert.Same(server.Get<ReservationReleaser>(), provider.GetService(scheduled[0].PeriodicTaskType));
        Assert.Same(server.Get<SettlementSweep>(), provider.GetService(scheduled[1].PeriodicTaskType));
        Assert.IsAssignableFrom<IPeriodicTask>(server.Get<ReservationReleaser>());
        Assert.IsAssignableFrom<IPeriodicTask>(server.Get<SettlementSweep>());
        // The hourly check waits for exchanges. The server has three loops for all periodic tasks, its own
        // and every plugin's, so the check is not one of them: it has a loop of its own.
        Assert.IsNotAssignableFrom<IPeriodicTask>(server.Get<SettlementHourlyCheck>());
        Assert.IsAssignableFrom<BackgroundService>(server.Get<SettlementHourlyCheck>());
        // So have the lookups of gift cards, which ask the exchange that redeemed a code, or did not.
        Assert.IsNotAssignableFrom<IPeriodicTask>(server.Get<GiftCardLookups>());
        Assert.IsAssignableFrom<BackgroundService>(server.Get<GiftCardLookups>());
        Assert.Equal(2, server.Own.Count(d => d.ServiceType == typeof(ScheduledTask)));

        // Before the server takes requests: first the claims are checked, then the report is written.
        Assert.Equal([typeof(ReconcileStartupTask), typeof(StartupReport)], provider.GetServices<IStartupTask>().Select(t => t.GetType()));
    }

    [Fact]
    public async Task The_plugin_registers_what_removes_its_data_and_a_way_to_stop_each_of_its_workers()
    {
        await using var server = Register();
        var provider = server.Provider;
        var hosted = provider.GetServices<IHostedService>().ToList();

        // One way to stop for every service the server runs, under the service's name, and it stops that
        // very service: a worker the removal does not know goes on reading tables that are gone.
        var workers = provider.GetServices<PluginWorker>().ToList();
        Assert.Equal(hosted.Select(service => service.GetType().Name), workers.Select(worker => worker.Name));
        Assert.Equal(hosted, workers.Select(worker => worker.StopAsync.Target));
        Assert.Equal(8, server.Own.Count(d => d.ServiceType == typeof(PluginWorker)));

        // One state for the removal, the pages, the checkout and the periodic work.
        Assert.Equal(1, server.Own.Count(d => d.ServiceType == typeof(RemovalState)));
        Assert.False(server.Get<RemovalState>().Begun);
        // The removal itself, with its side in BTCPay Server, waits to be started.
        Assert.IsType<BTCPayRemoval>(server.Get<IBTCPayRemoval>());
        Assert.IsType<BTCPayPluginUninstall>(server.Get<IPluginUninstall>());
        Assert.Equal(RemovalStage.NotStarted, server.Get<PluginRemoval>().Progress.Stage);
        Assert.Same(server.Get<PluginRemoval>(), server.Get<PluginRemoval>());
        Assert.False(server.Get<RemovalState>().Begun);
    }

    [Fact]
    public void The_order_to_uninstall_is_written_once_to_BTCPay_Server_s_own_list_of_orders()
    {
        var directory = Directory.CreateTempSubdirectory("exchangepay-plugins-");
        try
        {
            var plugins = new BTCPayServer.Plugins.PluginService([], null!,
                Options.Create(new BTCPayServer.Configuration.DataDirectories { PluginDir = directory.FullName }), null!, null!);
            var uninstall = new BTCPayPluginUninstall(new ServiceCollection().AddSingleton(plugins).BuildServiceProvider());
            // Another plugin's order is not this plugin's.
            plugins.UninstallPlugin("BTCPayServer.Plugins.Other");

            Assert.False(uninstall.Queued);
            uninstall.Queue();
            Assert.True(uninstall.Queued);
            // Asked again, as a removal that is started a second time asks: the order stands there once.
            uninstall.Queue();

            Assert.Equal(["delete:BTCPayServer.Plugins.Other", "delete:" + ExchangePayConstants.PluginIdentifier],
                File.ReadAllLines(Path.Join(directory.FullName, "commands")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        // A server without that list has no order waiting and can take none: the removal's page then says
        // how to uninstall by hand.
        var without = new BTCPayPluginUninstall(new ServiceCollection().BuildServiceProvider());
        Assert.False(without.Queued);
        Assert.Throws<InvalidOperationException>(without.Queue);
    }

    [Fact]
    public async Task What_a_service_asks_of_a_worker_reaches_the_one_worker_the_server_runs()
    {
        await using var server = Register();
        var provider = server.Provider;

        // A hint handed in goes to the watcher that reads, and what a page is told comes from the hub that
        // connects: a second watcher or hub behind the interface would take the hint and tell of nothing.
        Assert.Same(server.Get<DepositWatcher>(), server.Get<IDepositReadRequests>());
        Assert.Same(server.Get<PushHub>(), server.Get<IPushConnections>());
        Assert.Same(server.Get<DepositWatcher>(), Assert.Single(provider.GetServices<IDepositReadRequests>()));
        Assert.Same(server.Get<PushHub>(), Assert.Single(provider.GetServices<IPushConnections>()));
        Assert.Equal(1, server.Own.Count(d => d.ServiceType == typeof(IDepositReadRequests)));
        Assert.Equal(1, server.Own.Count(d => d.ServiceType == typeof(IPushConnections)));
        Assert.Equal(1, server.Own.Count(d => d.ServiceType == typeof(DepositWatcher)));
        Assert.Equal(1, server.Own.Count(d => d.ServiceType == typeof(PushHub)));
    }

    [Fact]
    public async Task The_plugin_registers_one_payout_method_for_every_asset_whose_code_fits()
    {
        await using var server = Register(before: s => s.AddSingleton<IPayoutGateway>(new FakePayoutGateway()));
        var provider = server.Provider;
        var assets = server.Get<ExchangePayAssets>();
        var handlers = provider.GetServices<IPayoutHandler>().ToList();

        Assert.True(server.Get<PayoutSupport>().Available);
        Assert.Equal(assets.All.Where(a => a.Code.Length <= 8).Select(a => $"{a.Code}-EXCHANGEPAY"),
            handlers.Select(h => h.PayoutMethodId.ToString()));
        Assert.All(handlers, h => Assert.True(h.PayoutMethodId.ToString().Length <= 20));
        Assert.Equal(assets.All.Select(a => a.Code).Where(c => c.Length <= 8), handlers.Select(h => h.Currency));

        // BTCPay finds the network it reads when it approves and prices a payout.
        var dictionary = new BTCPayServer.Payouts.PayoutMethodHandlerDictionary(handlers);
        var usdt = assets.All.Single(a => a.Code == "USDT");
        var network = BTCPayServer.Extensions.TryGetNetwork(dictionary, BTCPayServer.Payouts.PayoutMethodId.Parse("USDT-EXCHANGEPAY"));
        Assert.NotNull(network);
        Assert.Equal("USDT", network!.NBXplorerNetwork.CryptoCode);
        Assert.Equal(usdt.Decimals, network.Divisibility);
        // The network is the handler's own: BTCPay's network provider does not get it.
        Assert.Empty(server.Own.Where(d => d.ServiceType == typeof(BTCPayNetwork) || d.ServiceType == typeof(BTCPayNetworkBase)));
    }

    [Fact]
    public async Task The_plugin_registers_one_payment_method_for_every_asset()
    {
        await using var server = Register();
        var provider = server.Provider;
        var assets = server.Get<ExchangePayAssets>();
        var ids = assets.All.Select(a => ExchangePayAssets.GetPaymentMethodId(a.Code)).ToList();

        Assert.Equal(ids, provider.GetServices<IPaymentMethodHandler>().Select(h => h.PaymentMethodId));
        Assert.Equal(ids, provider.GetServices<ICheckoutModelExtension>().Select(e => e.PaymentMethodId));
        var names = provider.GetServices<PrettyNameProvider.UntranslatedPrettyName>().ToList();
        Assert.Equal(ids, names.Select(n => n.PaymentMethodId));
        Assert.Equal(assets.All.Select(a => a.Code), names.Select(n => n.Text));
        // BTCPay Server's own dictionary of payment methods takes them all.
        Assert.Equal(ids.Count, server.Get<PaymentMethodHandlerDictionary>().Count());
        // The asset BTCPay Server would price as a national currency is no payment method.
        Assert.Equal(["MNT"], assets.LeftOut);
        Assert.DoesNotContain(ExchangePayAssets.GetPaymentMethodId("MNT"), ids);
        Assert.Null(assets.ConfigurationError);

        // Each asset is a currency BTCPay Server can show amounts in.
        var currencies = await Assert.Single(provider.GetServices<CurrencyDataProvider>()).LoadCurrencyData(Cancel);
        Assert.Equal(assets.All.Select(a => (a.Code, a.Decimals, true)), currencies.Select(c => (c.Code, c.Divisibility, c.Crypto)));
    }

    [Fact]
    public async Task Every_place_the_plugin_adds_to_a_page_has_its_view()
    {
        await using var server = Register();

        var extensions = server.Provider.GetServices<IUIExtension>().Select(e => (e.Location, e.Partial)).ToList();

        Assert.Equal(
        [
            ("checkout-end", "ExchangePay/ExchangePayCheckout"),
            ("store-invoices-payments", "ExchangePay/ViewExchangePayPaymentData"),
            ("store-integrations-nav", "ExchangePay/StoreNav"),
            ("store-wallets-nav", "ExchangePay/StoreWalletsNav"),
            ("dashboard", "ExchangePay/DashboardBox"),
            ("dashboard-setup-guide-payment", "ExchangePay/DashboardSetupLine")
        ], extensions);
        // A place that names a view the plugin does not ship breaks the page it is added to.
        var views = typeof(ExchangePayPlugin).Assembly.GetCustomAttributes<RazorCompiledItemAttribute>().Select(a => a.Identifier).ToList();
        Assert.All(extensions, e => Assert.Contains($"/Views/Shared/{e.Partial}.cshtml", views));
    }

    [Fact]
    public async Task What_keeps_something_about_a_store_in_memory_is_made_once_for_the_whole_server()
    {
        await using var server = Register();

        // What the menu read, the names of a store's assets and the word that something of a store changed live in
        // memory. Made anew for every page they would keep nothing and read the database each time, and every one
        // made would go on listening to the changes for as long as the server runs.
        Assert.All(new[] { typeof(WalletsMenu), typeof(StoreNames), typeof(StoreChanges) }, type =>
            Assert.Equal(ServiceLifetime.Singleton, Assert.Single(server.Own, d => d.ServiceType == type).Lifetime));
        using var one = server.Provider.CreateScope();
        using var other = server.Provider.CreateScope();
        Assert.Same(one.ServiceProvider.GetRequiredService<WalletsMenu>(), other.ServiceProvider.GetRequiredService<WalletsMenu>());
    }

    [Fact]
    public async Task Every_service_of_the_plugin_that_one_of_its_views_asks_for_is_registered()
    {
        await using var server = Register();
        var plugin = typeof(ExchangePayPlugin).Assembly;

        // What a view asks for by name is a property of its compiled class, which the page fills from the services.
        var asked = plugin.GetCustomAttributes<RazorCompiledItemAttribute>()
            .SelectMany(view => view.Type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(p => p.IsDefined(typeof(Microsoft.AspNetCore.Mvc.Razor.Internal.RazorInjectAttribute)) && p.PropertyType.Assembly == plugin)
            .Select(p => p.PropertyType).Distinct().ToList();

        // Some of these views are drawn inside BTCPay Server's own pages: a service that is missing there breaks the
        // page, and BTCPay Server takes that as the plugin's crash.
        Assert.Contains(typeof(StoreDashboard), asked);
        Assert.Contains(typeof(WalletsMenu), asked);
        Assert.Contains(typeof(RemovalState), asked);
        Assert.All(asked, type => Assert.NotNull(server.Provider.GetService(type)));
    }

    [Fact]
    public async Task The_plugin_s_pages_are_handed_to_BTCPay_Server_s_search_once()
    {
        await using var server = Register();

        var own = server.Provider.GetServices<ISearchResultItemProvider>().Where(p => p.GetType().Assembly == typeof(ExchangePayPlugin).Assembly).ToList();

        Assert.IsType<PageSearch>(Assert.Single(own));
    }

    [Fact]
    public async Task The_plugin_s_reports_are_on_BTCPay_Server_s_page_of_reports_each_under_a_name_of_its_own()
    {
        await using var server = Register();

        var reports = server.Provider.GetServices<ReportProvider>().ToList();

        Assert.Equal([typeof(DepositsReport), typeof(SettlementRunsReport), typeof(PayoutWithdrawalsReport)], reports.Select(r => r.GetType()));
        // The page finds a report by its name, among BTCPay Server's own and other plugins'.
        Assert.Equal(["ExchangePay deposits", "ExchangePay settlement runs", "ExchangePay payout withdrawals"], reports.Select(r => r.Name));
        // It offers a report while the report says it is available: until the plugin's data is being removed.
        Assert.All(reports, report => Assert.True(report.IsAvailable()));
        server.Get<RemovalState>().Begin();
        Assert.All(reports, report => Assert.False(report.IsAvailable()));
    }

    [Theory]
    [InlineData("exchangepay-assets")]
    [InlineData("exchangepay_assets")]
    [InlineData("exchangepayassets")]
    [InlineData("EXCHANGEPAY_ASSETS")]
    public async Task The_extra_assets_are_read_under_every_spelling_the_setting_arrives_with(string key)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = "ARKM,PENDLE:8:2" }).Build();
        Assert.Equal("ARKM,PENDLE:8:2", ExchangePayPlugin.ReadAssetsSetting(configuration));

        // And through the registration they become payment methods like the built-in ones.
        await using var server = Register(new Dictionary<string, string?> { [key] = "ARKM,PENDLE:8:2" });
        var ids = server.Provider.GetServices<IPaymentMethodHandler>().Select(h => h.PaymentMethodId.ToString()).ToList();
        Assert.Contains("ARKM-EXCHANGEPAY", ids);
        Assert.Contains("PENDLE-EXCHANGEPAY", ids);
        Assert.Contains("USDT-EXCHANGEPAY", ids);
        Assert.Null(server.Get<ExchangePayAssets>().ConfigurationError);
    }

    [Fact]
    public void A_setting_that_is_not_there_or_empty_is_no_setting()
    {
        static IConfiguration With(params (string Key, string? Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

        Assert.Null(ExchangePayPlugin.ReadAssetsSetting(null));
        Assert.Null(ExchangePayPlugin.ReadAssetsSetting(With()));
        Assert.Null(ExchangePayPlugin.ReadAssetsSetting(With(("exchangepay-assets", "  "), ("something-else", "ARKM"))));
        // An empty value under one spelling does not hide the value under another.
        Assert.Equal("ARKM", ExchangePayPlugin.ReadAssetsSetting(With(("exchangepay-assets", ""), ("exchangepay_assets", "ARKM"))));
        // The key itself comes first.
        Assert.Equal("ARKM", ExchangePayPlugin.ReadAssetsSetting(With(("exchangepay-assets", "ARKM"), ("exchangepay_assets", "PENDLE"))));
    }

    [Fact]
    public async Task A_setting_that_cannot_be_read_costs_only_the_extra_assets_and_is_reported_at_the_start()
    {
        await using var plain = Register();
        await using var server = Register(new Dictionary<string, string?> { ["exchangepay-assets"] = "ARKM,X" });

        Assert.NotNull(server.Get<ExchangePayAssets>().ConfigurationError);
        Assert.Equal(
            plain.Provider.GetServices<IPaymentMethodHandler>().Select(h => h.PaymentMethodId),
            server.Provider.GetServices<IPaymentMethodHandler>().Select(h => h.PaymentMethodId));
        await server.Provider.GetServices<IStartupTask>().OfType<StartupReport>().Single().ExecuteAsync(Cancel);
        Assert.Contains(server.Logs.Of<StartupReport>(),
            l => l.Level == LogLevel.Warning && l.Message.StartsWith("ExchangePay: The setting 'exchangepay-assets' was ignored: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_start_up_configuration_the_built_in_assets_are_registered()
    {
        var services = new ServiceCollection();

        new ExchangePayPlugin().Execute(services);

        var assets = (ExchangePayAssets)services.Single(d => d.ServiceType == typeof(ExchangePayAssets)).ImplementationInstance!;
        Assert.Null(assets.ConfigurationError);
        Assert.Equal(ExchangePayAssets.FromConfiguration(null, ExchangePayAssets.ReadFiatCodes()).All.Select(a => a.Code), assets.All.Select(a => a.Code));
    }

#if DEBUG
    [Theory]
    [InlineData("exchangepay-standin")]
    [InlineData("EXCHANGEPAY_STANDIN")]
    public async Task In_a_Debug_build_the_plugin_reads_the_stand_in_from_the_server_s_configuration(string key)
    {
        await using var server = Register(new Dictionary<string, string?> { [key] = "bitstamp=https://127.0.0.1:23443/api/v2/" },
            pretendExchanges: false);

        // Neither factory is the plugin's own: the stand-in is in front of both.
        Assert.IsNotType<ExchangeClientFactory>(Assert.Single(server.Provider.GetServices<IExchangeClientFactory>()));
        Assert.IsNotType<PushClientFactory>(Assert.Single(server.Provider.GetServices<IPushClientFactory>()));
        foreach (var task in server.Provider.GetServices<IStartupTask>().Where(t => t is not ReconcileStartupTask))
            await task.ExecuteAsync(TestContext.Current.CancellationToken);
        Assert.Contains(server.Logs.Of<StandInExchange>(), l => l.Level == LogLevel.Warning && l.Everything.Contains("https://127.0.0.1:23443/api/v2/"));
    }
#endif

    [Fact]
    public async Task On_a_server_the_plugin_works_on_BTCPay_Server_s_invoices_payments_and_stores()
    {
        await using var server = Register(pretendExchanges: false);

        Assert.IsType<BTCPayInvoiceLookup>(Assert.Single(server.Provider.GetServices<IInvoiceLookup>()));
        Assert.IsType<BTCPayPaymentRecorder>(Assert.Single(server.Provider.GetServices<IPaymentRecorder>()));
        Assert.IsType<BTCPayStoreGateway>(Assert.Single(server.Provider.GetServices<IStoreGateway>()));
        Assert.IsType<BTCPayStoreRates>(Assert.Single(server.Provider.GetServices<IStoreRates>()));
        Assert.IsType<ExchangeClientFactory>(Assert.Single(server.Provider.GetServices<IExchangeClientFactory>()));
        Assert.IsType<PushClientFactory>(Assert.Single(server.Provider.GetServices<IPushClientFactory>()));
        Assert.Same(TimeProvider.System, server.Get<TimeProvider>());
        // The plugin depends on the version of BTCPay Server it was written against.
        var dependency = Assert.Single(new ExchangePayPlugin().Dependencies);
        Assert.Equal((nameof(BTCPayServer), ">=2.5.0"), (dependency.Identifier, dependency.Condition));
    }

    [Fact]
    public async Task What_the_server_registered_before_the_plugin_is_kept()
    {
        var (lookup, recorder, stores) = (new FakeInvoiceLookup(), new FakePaymentRecorder(), new FakeStores());
        var time = new FixedTime(TestHost.Start);
        await using var server = Register(time: time, before: services =>
        {
            services.AddSingleton<IInvoiceLookup>(lookup);
            services.AddSingleton<IPaymentRecorder>(recorder);
            services.AddSingleton<IStoreGateway>(stores);
        });

        Assert.Same(lookup, Assert.Single(server.Provider.GetServices<IInvoiceLookup>()));
        Assert.Same(recorder, Assert.Single(server.Provider.GetServices<IPaymentRecorder>()));
        Assert.Same(stores, Assert.Single(server.Provider.GetServices<IStoreGateway>()));
        Assert.Same(time, Assert.Single(server.Provider.GetServices<TimeProvider>()));
        Assert.IsType<FakeExchangeClientFactory>(Assert.Single(server.Provider.GetServices<IExchangeClientFactory>()));
        Assert.IsType<FakePushClientFactory>(Assert.Single(server.Provider.GetServices<IPushClientFactory>()));
    }

    [Fact]
    public async Task Everything_the_plugin_registers_can_be_built()
    {
        await using var server = Register();
        await using var scope = server.Provider.CreateAsyncScope();

        var built = 0;
        foreach (var type in server.Own.Where(d => !d.IsKeyedService && !d.ServiceType.IsGenericTypeDefinition).Select(d => d.ServiceType).Distinct())
        {
            // Asking for all of a kind builds every registration of it, not only the last.
            var all = scope.ServiceProvider.GetServices(type).ToList();
            Assert.NotEmpty(all);
            Assert.All(all, Assert.NotNull);
            built += all.Count;
        }

        Assert.True(built > 80, $"{built} services were built");
        Assert.DoesNotContain(server.Logs.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_plugin_s_database_is_brought_up_to_date_by_the_server_s_own_migration_step()
    {
        await database.ResetAsync();
        await using var server = Register();

        var executor = Assert.Single(server.Provider.GetServices<IMigrationExecutor>());
        Assert.IsType<DbContextMigrationExecutor<ExchangePayDbContext>>(executor);
        // The database of the tests is the same schema under the same history table: nothing is left to do,
        // and nothing breaks when the step runs again at the next start.
        await executor.Execute(Cancel);
        await executor.Execute(Cancel);

        await using var db = await server.Get<IDbContextFactory<ExchangePayDbContext>>().CreateDbContextAsync(Cancel);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Cancel));
        Assert.Equal(0, await db.Reservations.CountAsync(Cancel));
    }

    [Fact]
    public async Task The_background_services_start_and_stop_together_on_a_server_without_accounts()
    {
        await database.ResetAsync();
        await using var server = Register();
        var services = server.Provider.GetServices<IHostedService>().ToList();

        foreach (var service in services)
            await service.StartAsync(Cancel);
        // An invoice the plugin has no part in goes past the listener while the others are running.
        var listener = server.Get<InvoiceEventListener>();
        var invoice = server.Get<InvoiceRepository>().CreateNewInvoice("some-store");
        invoice.SetPaymentPrompts(new PaymentPromptDictionary());
        server.Get<EventAggregator>().Publish(new InvoiceEvent(invoice, InvoiceEvent.PaidInFull));
        await listener.WaitForPendingEventsAsync(Cancel);
        Assert.All(services.OfType<BackgroundService>(), s => Assert.False(s.ExecuteTask!.IsCompleted));
        foreach (var service in Enumerable.Reverse(services))
            await service.StopAsync(Cancel);

        Assert.Equal(7, services.OfType<BackgroundService>().Count());
        // Each has ended, and none with an error. One that is stopped before its work began ends
        // cancelled: the host starts the work on another thread, which on a busy machine can come
        // after the stop.
        Assert.All(services.OfType<BackgroundService>(), s => Assert.True(s.ExecuteTask is { IsCompleted: true, IsFaulted: false }));
        Assert.DoesNotContain(server.Logs.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task BTCPay_Server_s_launcher_of_periodic_tasks_gives_a_due_claim_back()
    {
        // One process made the claim...
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var claim = await host.ReserveAsync(Store, "inv-1");
        host.Time.Now = claim.ReleaseAt;
        // ...and a server with nothing but the plugin's own registration finds it due. BTCPay Server does not
        // know the invoice, so nothing can be credited to it any more.
        await using var server = Register(time: host.Time, logs: host.Logs);
        await using (var db = server.Get<ApplicationDbContextFactory>().CreateContext())
            await db.Database.MigrateAsync(Cancel);
        var launcher = new PeriodicTaskLauncherHostedService(server.Provider, server.Get<ILoggerFactory>());

        await using (await Running.StartAsync(launcher))
            await UntilAsync(async () => !(await host.Reservations.GetAsync(claim.Id))!.Active, "the claim is given back");

        var row = (await host.Reservations.GetAsync(claim.Id))!;
        Assert.Equal((false, (DateTimeOffset?)claim.ReleaseAt), (row.Active, row.ReleasedAt));
        Assert.Contains(host.Logs.Of<ReservationReleaser>(), l => l.Message == $"Invoice inv-1: the claim on account {claim.AccountId} for USDT was given back");
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Warning);
    }
}
