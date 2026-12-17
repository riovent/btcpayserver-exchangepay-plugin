using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What BTCPay Server goes on asking of the plugin until it restarts, once the removal of the plugin's
/// data has begun: pages, new invoices, the periodic work, names and payout offers. Each must answer
/// without the tables, and none may start something the removal would cut off unseen.
/// </summary>
public sealed class RemovalGateTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-gates";
    private const string Refusal = "can't be paid this way any more";

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    [Fact]
    public void Every_page_of_the_plugin_stops_with_the_removal_but_the_removal_s_own()
    {
        var controllers = typeof(ExchangePayPlugin).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type))
            .ToList();

        Assert.Contains(typeof(ExchangePayRemovalController), controllers);
        Assert.True(controllers.Count > 5, "The controllers of the plugin were not found.");
        Assert.All(controllers, controller =>
        {
            var stops = controller.GetCustomAttributes(typeof(StopsWithRemovalAttribute), inherit: true).Length;
            Assert.True(stops == (controller == typeof(ExchangePayRemovalController) ? 0 : 1), controller.Name);
        });
    }

    [Fact]
    public async Task A_request_counts_as_work_while_it_runs_and_is_answered_not_found_once_the_removal_began()
    {
        var state = new RemovalState();
        var services = new ServiceCollection().AddSingleton(state).BuildServiceProvider();
        ResourceExecutingContext Request() => new(
            new ActionContext(new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor()), [], []);
        var filter = new StopsWithRemovalAttribute();

        var atWork = -1;
        var early = Request();
        await filter.OnResourceExecutionAsync(early, () =>
        {
            atWork = state.AtWork;
            return Task.FromResult(new ResourceExecutedContext(early, []));
        });
        // A request that fails gives its turn back like any other.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            filter.OnResourceExecutionAsync(Request(), () => throw new InvalidOperationException("The page failed.")));

        Assert.Equal(1, atWork);
        Assert.Null(early.Result);
        Assert.Equal(0, state.AtWork);

        state.Begin();
        var ran = false;
        var late = Request();
        await filter.OnResourceExecutionAsync(late, () =>
        {
            ran = true;
            return Task.FromResult(new ResourceExecutedContext(late, []));
        });

        Assert.False(ran);
        Assert.IsType<NotFoundResult>(late.Result);
        Assert.Equal(0, state.AtWork);
    }

    [Fact]
    public async Task An_invoice_made_once_the_removal_began_gets_no_prompt_of_the_plugin_and_none_is_opened()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);
        var state = checkout.Host.Get<RemovalState>();
        var earlier = await checkout.CreateInvoiceAsync(store, 40m);
        Assert.NotNull((await checkout.InvoiceAsync(earlier.Id)).GetPaymentPrompt(Checkout.Id()));

        state.Begin();
        var created = await checkout.CreateInvoiceAsync(store, 40m);
        var opening = await checkout.OpenAsync(earlier.Id);

        // BTCPay Server makes the invoice without the method, and says why in the invoice's own log.
        Assert.Equal(PaymentMethodContext.ContextStatus.Failed, created.StatusOf());
        Assert.Empty((await checkout.InvoiceAsync(created.Id)).GetPaymentPrompts());
        Assert.Contains(Refusal, created.LogText);
        // A prompt from before is not opened either: nobody gets an address that nobody watches.
        Assert.False(opening.Ok);
        Assert.Contains(Refusal, opening.Log);
        Assert.False((await checkout.InvoiceAsync(earlier.Id)).GetPaymentPrompt(Checkout.Id())!.Activated);
        Assert.Equal(0, state.AtWork);
    }

    [Fact]
    public async Task What_BTCPay_Server_goes_on_calling_leaves_the_tables_alone_once_the_removal_began()
    {
        // The tables are dropped in this test, as the removal drops them: the database is the test's alone.
        await using var own = new TestDatabase();
        await own.InitializeAsync();
        await using var host = await TestHost.CreateAsync(own);
        var account = await host.AddAccountAsync(Store, "okx", configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
        });
        await own.ExecuteAsync(
            $"UPDATE \"{ExchangePayConstants.DatabaseSchema}\".\"Accounts\" SET \"PayPayouts\" = true, \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        var offers = host.Get<PayoutOffers>();
        await offers.RefreshAsync();
        Assert.True(offers.IsOffered(Store, "USDT"));
        var builtIn = await host.Names.GetOrBuiltInAsync(null);
        Assert.NotSame(builtIn, await host.Names.GetOrBuiltInAsync(Store));

        host.Get<RemovalState>().Begin();
        await own.ExecuteAsync($"DROP SCHEMA \"{ExchangePayConstants.DatabaseSchema}\" CASCADE");
        var logged = host.Logs.Lines.Count;
        await host.Releaser.Do(CancellationToken.None);
        await host.Get<SettlementSweep>().Do(CancellationToken.None);
        var names = await host.Names.GetOrBuiltInAsync(Store);

        Assert.Same(builtIn, names);
        // The list in memory still knows the account; the offer is gone with the removal's start.
        Assert.False(offers.IsOffered(Store, "USDT"));
        // Nothing reached for a table: a read would have failed and been written to the log.
        Assert.DoesNotContain(host.Logs.Lines.Skip(logged), line => line.Level >= LogLevel.Warning);
    }
}
