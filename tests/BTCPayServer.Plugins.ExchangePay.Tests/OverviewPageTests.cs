using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Reflection;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Rating;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The overview page of a store: every thing it can say, once in the state where it says it and once in the
/// state where it stays silent, what is left of the page when a part can't be read, and that nothing of a
/// key reaches it.
/// </summary>
public sealed class OverviewPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-overview";
    private const string Other = "store-overview-other";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly string Tron = NetworkCatalog.DisplayName("tron", "TRX");
    private static readonly string Ethereum = NetworkCatalog.DisplayName("ethereum", "ETH");

    /// <param name="plan">The default rate rules the plugin registered. Left out: the ones of a server that had no rule for any of the plugin's assets but BTC.</param>
    /// <param name="others">The default rules of the server that are not the plugin's. Left out: none that has a rule for an asset of the plugin's.</param>
    private static UIExchangePayOverviewController Controller(TestHost host, string store = Store, StoreData? data = null,
        ExchangePayDefaultRules.Plan? plan = null, ExchangePayDefaultRules.Others? others = null) =>
        Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck, host.Assets,
            plan ?? ExchangePayDefaultRules.Build(host.Assets.All, []), others ?? ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), store, data);

    /// <summary>A store that accepts the given assets on every network.</summary>
    private static StoreData Accepting(params string[] assets) => AcceptingIn(Store, assets);

    private static StoreData AcceptingIn(string storeId, params string[] assets)
    {
        var store = new StoreData { Id = storeId, StoreName = "Test store" };
        foreach (var asset in assets)
            Assert.True(StoreAssets.SetAccepted(store, asset, true));
        return store;
    }

    private static async Task<OverviewViewModel> OpenAsync(TestHost host, StoreData? data = null, string store = Store)
    {
        var result = await Controller(host, store, data).Overview();
        Assert.Equal("/Views/ExchangePay/Overview.cshtml", Pages.ViewName(result));
        return Pages.Model<OverviewViewModel>(result);
    }

    private static async Task<OverviewViewModel> CheckAsync(TestHost host, StoreData? data = null)
    {
        var result = await Controller(host, Store, data).CheckRates();
        Assert.Equal("/Views/ExchangePay/Overview.cshtml", Pages.ViewName(result));
        return Pages.Model<OverviewViewModel>(result);
    }

    /// <summary>Everything the page could print for the store, as one text.</summary>
    private static async Task<string> EverythingAsync(TestHost host, StoreData? data = null, string store = Store, bool checkRates = false)
    {
        var controller = Controller(host, store, data);
        var result = checkRates ? await controller.CheckRates() : await controller.Overview();
        return Pages.Everything(controller, result);
    }

    /// <summary>A deposit on an account no invoice waits on, found by reading the account.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id = "dep-1")
    {
        account.Exchange.Put(host.Deposit(id, 25m));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    /// <summary>A deposit the rules credited to an invoice that waited on the account.</summary>
    private static async Task<DepositData> CreditedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state, string store = Store)
    {
        await host.ReserveAsync(store, invoiceId);
        account.Exchange.Put(host.Deposit(id, 40m, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        return deposit;
    }

    /// <summary>
    /// A deposit that was credited before the exchange had finished it and that the exchange then finished
    /// as <paramref name="end"/>, at a moment when the invoice's payment could not be written.
    /// </summary>
    private static async Task<DepositData> BehindAsync(TestHost host, TestAccount account, string invoiceId, string id, DepositState end)
    {
        var deposit = await CreditedAsync(host, account, invoiceId, id, DepositState.Processing);
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        account.Exchange.Put(host.Deposit(id, 40m, state: end, timestamp: deposit.Timestamp));
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        host.Payments.Failure = null;
        var row = await host.DepositAsync(id);
        Assert.Equal((end, "Processing"), (row.State, row.PaymentStatus));
        return row;
    }

    /// <summary>Every invoice ran out and BTCPay Server stopped watching it this very moment.</summary>
    private static async Task StopWatchingAsync(TestHost host)
    {
        var reservations = await host.AllReservationsAsync();
        foreach (var reservation in reservations.Where(r => r.ReleasedAt is null))
            await host.Reservations.ReleaseAsync(reservation.Id);
        var end = reservations.Max(r => r.LateUntil);
        if (end > host.Now)
            host.Time.Now = end;
    }

    /// <summary>
    /// The database of the tests, with something done once, right after one of the statements that are sent
    /// through it: the <paramref name="after"/>-th, counted from 1 over every context it hands out.
    /// </summary>
    private sealed class InterruptedDatabase(TestDatabase database, int after, Func<Task> interruption) : IDbContextFactory<ExchangePayDbContext>
    {
        private int _statements;

        private async ValueTask CountAsync()
        {
            if (Interlocked.Increment(ref _statements) == after)
                await interruption();
        }

        public ExchangePayDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ExchangePayDbContext>();
            options.UseBTCPayServerDatabase(database.ConnectionString, ExchangePayConstants.MigrationsHistoryTable);
            options.AddInterceptors(new Interruption(this));
            return new ExchangePayDbContext(options.Options);
        }

        private sealed class Interruption(InterruptedDatabase owner) : DbCommandInterceptor
        {
            public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
                DbDataReader result, CancellationToken cancellationToken = default)
            {
                await owner.CountAsync();
                return result;
            }
        }
    }

    /// <summary>What the row of an unfinished deposit says under "What the server does by itself".</summary>
    private static string OutlookOf(RenderedView page, DepositData deposit) =>
        page.TextOf($"#UnfinishedRows tr[data-deposit-id='{deposit.Id}'] td:nth-child(6)");

    /// <summary>The page of one deposit as a browser gets it.</summary>
    private static async Task<RenderedView> RenderDepositAsync(TestHost host, DepositData deposit)
    {
        var controller = Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices,
            host.Assets, host.Time, host.Names, new PlainLocalizer()), Store);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), await controller.Deposit(deposit.Id));
    }

    /// <summary>A time as a page prints it before the browser puts it into its own words.</summary>
    private static string Printed(DateTimeOffset time) => time.ToString("g", CultureInfo.InvariantCulture);

    /// <summary>The page as a browser gets it.</summary>
    private static async Task<RenderedView> RenderAsync(TestHost host, StoreData? data = null, string store = Store, bool checkRates = false,
        ExchangePayDefaultRules.Plan? plan = null, ExchangePayDefaultRules.Others? others = null)
    {
        var controller = Controller(host, store, data, plan, others);
        return checkRates
            ? await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.CheckRates), await controller.CheckRates())
            : await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), await controller.Overview());
    }

    /// <summary>What the row of an unfinished deposit says under "At the exchange".</summary>
    private static string StateOf(RenderedView page, DepositData deposit) =>
        page.TextOf($"#UnfinishedRows tr[data-deposit-id='{deposit.Id}'] td:nth-child(4)");

    private static ExchangeCredentials CredentialsOf(TestHost host, AccountData row) =>
        host.Get<ExchangeClientProvider>().GetOptions(row, ExchangeClientProvider.GetDescriptor(row), null).Credentials;

    private static AccountStatus StatusOf(OverviewViewModel model, TestAccount account)
    {
        Assert.NotNull(model.Accounts);
        return Assert.Single(model.Accounts, a => a.Id == account.Id);
    }

    private static AssetLoad LoadOf(OverviewViewModel model, string asset)
    {
        Assert.NotNull(model.Load);
        Assert.NotNull(model.Load.Assets);
        return Assert.Single(model.Load.Assets, a => a.Asset == asset);
    }

    // ---- Where the page is and who gets in ----------------------------------------------------------

    [Fact]
    public void The_page_is_the_plugin_s_first_address_in_a_store_and_guarded_like_every_other_page()
    {
        var type = typeof(UIExchangePayOverviewController);

        // The route prefix, the permission and the anti-forgery check are the base class's; the page adds
        // nothing of its own to them and takes nothing away.
        Assert.True(typeof(ExchangePayStoreController).IsAssignableFrom(type));
        Assert.DoesNotContain(type.GetCustomAttributes(inherit: false),
            a => a is AuthorizeAttribute or AllowAnonymousAttribute or RouteAttribute or IgnoreAntiforgeryTokenAttribute);
        var route = Assert.Single(typeof(ExchangePayStoreController).GetCustomAttributes<RouteAttribute>());
        Assert.Equal("plugins/{storeId}/exchangepay", route.Template);
        var authorize = Assert.Single(typeof(ExchangePayStoreController).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(Policies.CanModifyStoreSettings, authorize.Policy);
        Assert.Equal(BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie, authorize.AuthenticationSchemes);
        Assert.NotNull(typeof(ExchangePayStoreController).GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());

        var open = type.GetMethod(nameof(UIExchangePayOverviewController.Overview))!;
        Assert.Equal("", Assert.Single(open.GetCustomAttributes<HttpGetAttribute>()).Template);
        // Asking for rates sends requests, so it is never done by following a link.
        var check = type.GetMethod(nameof(UIExchangePayOverviewController.CheckRates))!;
        Assert.Equal("rates", Assert.Single(check.GetCustomAttributes<HttpPostAttribute>()).Template);
        Assert.Empty(check.GetCustomAttributes<HttpGetAttribute>());
        // The same address without the form is an address of its own, and not the check.
        var address = type.GetMethod(nameof(UIExchangePayOverviewController.Rates))!;
        Assert.Equal("rates", Assert.Single(address.GetCustomAttributes<HttpGetAttribute>()).Template);
        Assert.Empty(address.GetCustomAttributes<HttpPostAttribute>());
        Assert.All(new[] { open, check, address }, action => Assert.DoesNotContain(action.GetCustomAttributes(inherit: false),
            a => a is AuthorizeAttribute or AllowAnonymousAttribute or IgnoreAntiforgeryTokenAttribute));
    }

    [Fact]
    public async Task The_address_a_check_leaves_in_the_browser_leads_to_the_page_and_asks_for_no_rate()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = Accepting("USDT");

        // After a check the browser stands at the address of the form. The page there posts to the same address.
        var checkedPage = await RenderAsync(host, store, checkRates: true);
        Assert.Equal($"/plugins/{Store}/exchangepay/rates", checkedPage.Attribute("#CheckRatesForm", "action"));
        Assert.Equal("post", checkedPage.Attribute("#CheckRatesForm", "method"));
        var asked = host.Rates.Asked.Count;
        Assert.True(asked > 0);

        // Opened without the form, the address is not a dead end and not a check.
        var result = Controller(host, Store, store).Rates();

        var redirect = Pages.Redirect(result, nameof(UIExchangePayOverviewController.Overview));
        Assert.Null(redirect.ControllerName);
        Assert.Equal(Store, redirect.RouteValues?["storeId"]);
        Assert.Equal(asked, host.Rates.Asked.Count);
    }

    // ---- What is missing ----------------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_an_account_is_told_to_connect_one_and_that_no_invoice_is_created()
    {
        await using var host = await TestHost.CreateAsync(database);

        var model = await OpenAsync(host);

        Assert.Equal(Store, model.StoreId);
        Assert.NotNull(model.Setup);
        // Accepting an asset comes after the account: one thing to do at a time.
        Assert.Equal([new SetupItemViewModel(SetupProblem.NoAccount)], model.Setup.Items);
        Assert.True(model.Setup.InvoicesRefused);
        // Every other part is there and empty, none of them an error.
        Assert.NotNull(model.Accounts);
        Assert.Empty(model.Accounts);
        Assert.NotNull(model.Deposits);
        Assert.Equal((0, 0, 0), (model.Deposits.Waiting, model.Deposits.Unfinished, model.Deposits.NotFollowed));
        Assert.Empty(model.Deposits.Newest);
        Assert.NotNull(model.Rates);
        Assert.Empty(model.Rates.Assets);
        Assert.NotNull(model.Load);
        Assert.NotNull(model.Load.Assets);
        Assert.Empty(model.Load.Assets);
    }

    [Fact]
    public async Task A_store_that_has_another_payment_method_is_not_told_that_invoices_are_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        store.SetPaymentMethodConfig(new BTCPayServer.Payments.PaymentMethodId("BTC-CHAIN"), new JObject());

        var model = await OpenAsync(host, store);

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.NoAccount)], model.Setup.Items);
        Assert.False(model.Setup.InvoicesRefused);
    }

    [Fact]
    public async Task Accounts_without_an_accepted_asset_are_told_that_nothing_is_accepted_and_that_invoices_are_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var model = await OpenAsync(host);

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.NoAsset)], model.Setup.Items);
        Assert.True(model.Setup.InvoicesRefused);
    }

    [Fact]
    public async Task An_asset_that_was_switched_off_again_counts_as_not_accepted()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = Accepting("USDT");
        Assert.True(StoreAssets.SetAccepted(store, "USDT", false));

        var model = await OpenAsync(host, store);

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.NoAsset)], model.Setup.Items);
        Assert.True(model.Setup.InvoicesRefused);
        Assert.NotNull(model.Rates);
        Assert.Empty(model.Rates.Assets);
    }

    [Fact]
    public async Task A_store_that_is_set_up_is_told_nothing_about_setting_it_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Setup);
        Assert.Empty(model.Setup.Items);
        Assert.False(model.Setup.InvoicesRefused);
    }

    [Fact]
    public async Task Accounts_that_cannot_receive_are_named_once_and_not_again_for_every_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, enabled: false);
        var refused = await host.AddAccountAsync(Store);
        refused.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, refused.Id);

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.NoReceivingAccount)], model.Setup.Items);
        // The asset is accepted, so BTCPay Server does create invoices; nobody can pay them through ExchangePay.
        Assert.False(model.Setup.InvoicesRefused);
    }

    // ---- What is missing, in the page's words -------------------------------------------------------

    /// <summary>The sentence of one line under "what is missing", without its link.</summary>
    private static string Missing(RenderedView page, SetupProblem problem, string? asset = null) =>
        page.TextOf($"[data-setup='{problem}']{(asset is null ? "" : $"[data-asset='{asset}']")} > span");

    [Fact]
    public async Task An_invoice_shows_an_accepted_asset_no_account_takes_and_the_page_says_what_its_payer_gets()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync("store-" + Guid.NewGuid().ToString("N")[..16], ["USDT", "USDC"]);
        await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDC", "tron", "TRX"));

        // What BTCPay Server makes of it: the invoice has USDT although no account takes it, and the payer
        // who opens USDT gets nothing to pay to.
        var created = await checkout.CreateInvoiceAsync(store);
        Assert.False((await checkout.PromptAsync(created.Id, "USDT")).Activated);
        var opening = await checkout.OpenAsync(created.Id, "USDT");
        Assert.False(opening.Ok);
        Assert.Null((await checkout.PromptAsync(created.Id, "USDT")).Destination);

        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal("USDT is accepted, but none of the accounts that can receive takes it right now. A new invoice can still show USDT " +
                     "in its checkout, but a payer who picks it there gets no address to pay to.",
            Missing(page, SetupProblem.AssetWithoutAccount, "USDT"));
        Assert.DoesNotContain("do not offer", page.Text);
    }

    [Fact]
    public async Task Every_line_about_what_is_missing_says_what_a_payer_gets_and_none_that_invoices_leave_the_asset_out()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        // Nothing accepted.
        var nothing = await RenderAsync(host);
        Assert.Equal("No asset is accepted, so no new invoice can be paid through ExchangePay.", Missing(nothing, SetupProblem.NoAsset));

        // Every network the asset could be paid on is switched off, and another asset's settings can't be read.
        var store = Accepting("USDT");
        Assert.True(StoreAssets.SetNetworks(store, "USDT", ["bsc"]));
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDC"), new JObject { ["networks"] = "tron" });
        var page = await RenderAsync(host, store);
        Assert.Equal("USDT is accepted, but every network it could be paid on is switched off for this store. A new invoice can still " +
                     "show USDT in its checkout, but a payer who picks it there gets no address to pay to.",
            Missing(page, SetupProblem.AssetWithoutNetwork, "USDT"));
        Assert.Equal("The saved settings of USDC can't be read. Until they are saved again, a payer who picks USDC in a checkout gets " +
                     "no new address to pay to. Open the asset and save it again.",
            Missing(page, SetupProblem.AssetUnreadable, "USDC"));

        // No account can receive.
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Enabled = false })).Ok);
        var closed = await RenderAsync(host, Accepting("USDT"));
        Assert.Equal("None of this store's accounts can receive right now: they are disabled, or their key does not work. Until one can, " +
                     "no new invoice can be paid through ExchangePay: a payer who picks one of its assets gets no address to pay to.",
            Missing(closed, SetupProblem.NoReceivingAccount));

        Assert.All(new[] { nothing, page, closed }, p =>
        {
            Assert.DoesNotContain("do not offer", p.Text);
            Assert.DoesNotContain("offer no", p.Text);
            Assert.DoesNotContain("offer nothing", p.Text);
        });
    }

    [Fact]
    public async Task An_accepted_asset_no_receiving_account_takes_is_named()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var model = await OpenAsync(host, Accepting("USDT", "USDC"));

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.AssetWithoutAccount, "USDC")], model.Setup.Items);
        Assert.False(model.Setup.InvoicesRefused);
    }

    [Fact]
    public async Task An_accepted_asset_whose_every_network_is_switched_off_is_named()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = Accepting("USDT");
        // The store keeps payers to a network none of its accounts takes the asset on.
        Assert.True(StoreAssets.SetNetworks(store, "USDT", ["bsc"]));

        var model = await OpenAsync(host, store);

        Assert.NotNull(model.Setup);
        Assert.Equal([new SetupItemViewModel(SetupProblem.AssetWithoutNetwork, "USDT")], model.Setup.Items);

        // With a network an account takes, nothing is missing.
        Assert.True(StoreAssets.SetNetworks(store, "USDT", ["bsc", "tron"]));
        Assert.Empty((await OpenAsync(host, store)).Setup!.Items);
    }

    [Fact]
    public async Task Settings_of_an_asset_that_cannot_be_read_are_named()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var store = Accepting("USDC");
        store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId("USDT"), new JObject { ["networks"] = "tron" });

        var model = await OpenAsync(host, store);

        Assert.NotNull(model.Setup);
        Assert.Equal(
        [
            new SetupItemViewModel(SetupProblem.AssetUnreadable, "USDT"),
            new SetupItemViewModel(SetupProblem.AssetWithoutAccount, "USDC")
        ], model.Setup.Items);
        // An asset whose settings can't be read is not asked a rate for: nobody can pay with it.
        Assert.NotNull(model.Rates);
        Assert.Equal(["USDC"], model.Rates.Assets);
    }

    // ---- Rates ------------------------------------------------------------------------------------

    [Fact]
    public async Task Opening_the_page_reads_the_rate_rules_and_asks_no_rate_source()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        host.Rates.Currency = "EUR";

        var model = await OpenAsync(host, Accepting("USDT", "USDC"));

        Assert.NotNull(model.Rates);
        Assert.Equal("EUR", model.Rates.Currency);
        Assert.Equal(["USDC", "USDT"], model.Rates.Assets.Order().ToArray());
        Assert.False(model.Rates.Scripted);
        Assert.False(model.Rates.DefaultsBehind);
        Assert.Empty(model.Rates.Unpriced);
        Assert.Null(model.Rates.Checked);
        Assert.Equal(1, host.Rates.Described);
        Assert.Empty(host.Rates.Asked);
    }

    [Fact]
    public async Task Scripted_rate_rules_and_assets_no_rule_prices_are_told_without_a_check()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        host.Rates.Scripted = true;
        host.Rates.DefaultsBehind = true;
        host.Rates.Unpriced.Add(new RateAnswer
        {
            Asset = "USDT", Currency = "USD", Problem = RateProblem.NoRule, MissingRules = ["USDT_USD"], Rule = "ERR_NO_RULE_MATCH(USDT_USD)"
        });
        // Not accepted by this store, so nothing to say about it.
        host.Rates.Unpriced.Add(new RateAnswer { Asset = "ETH", Currency = "USD", Problem = RateProblem.NoRule, MissingRules = ["ETH_USD"] });

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Rates);
        Assert.True(model.Rates.Scripted);
        Assert.True(model.Rates.DefaultsBehind);
        var unpriced = Assert.Single(model.Rates.Unpriced);
        Assert.Equal(("USDT", RateProblem.NoRule), (unpriced.Asset, unpriced.Problem));
        Assert.Equal(["USDT_USD"], unpriced.MissingRules);
        Assert.Empty(host.Rates.Asked);
    }

    /// <summary>A store whose rate rules are a script that has no rule for the asset.</summary>
    private static void ScriptWithout(TestHost host, string asset)
    {
        host.Rates.Scripted = true;
        host.Rates.Unpriced.Add(new RateAnswer
        {
            Asset = asset, Currency = "USD", Problem = RateProblem.NoRule, MissingRules = [asset + "_USD"], Rule = $"ERR_NO_RULE_MATCH({asset}_USD)"
        });
    }

    [Fact]
    public async Task The_example_beside_a_script_is_the_rules_the_plugin_registered_for_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");

        var page = await RenderAsync(host, Accepting("ETH"));

        Assert.Equal("Without a script, ETH gets its rate from the default rules. ExchangePay registered these, which price ETH:",
            page.TextOf("#ExampleLead"));
        // ETH goes through USDT, so the rules of USDT belong to the answer: without them the two lines of ETH price nothing.
        Assert.Equal("USDT_USD = 1; USDT_BTC = USD_BTC; USDT_X = USDT_BTC * BTC_X; ETH_X = ETH_USDT * USDT_X; ETH_USDT = cex(ETH_USDT);",
            page.TextOf("#ScriptedRates pre"));
        Assert.False(page.Has("#ExampleElsewhere, #NoExample, #AnchorElsewhere"));
    }

    [Fact]
    public async Task No_rule_is_made_up_for_an_asset_BTCPay_Server_prices_itself()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "BTC");

        var page = await RenderAsync(host, Accepting("BTC"));

        // The plugin registers nothing for BTC, so there is nothing of its own to show: a rule "through USDT"
        // was never in force, and beside the rules of USDT it would define each of the two through the other.
        Assert.False(page.Has("#ScriptedRates pre"));
        Assert.Equal("Without a script, BTC gets its rate from the default rules. ExchangePay registered none for it: " +
                     "BTCPay Server's own default rules, or another plugin's, price BTC.", page.TextOf("#ExampleElsewhere"));
        Assert.DoesNotContain("BTC_USDT", page.Text);
    }

    [Fact]
    public async Task No_rule_is_made_up_for_an_asset_another_plugin_priced_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");
        var plan = ExchangePayDefaultRules.Build(host.Assets.All, ["ETH_X = other(ETH_X);"]);
        Assert.Contains("ETH", plan.AlreadyPriced);

        var page = await RenderAsync(host, Accepting("ETH"), plan: plan);

        Assert.False(page.Has("#ScriptedRates pre"));
        Assert.Equal("Without a script, ETH gets its rate from the default rules. ExchangePay registered none for it: " +
                     "BTCPay Server's own default rules, or another plugin's, price ETH.", page.TextOf("#ExampleElsewhere"));
        Assert.DoesNotContain("ETH_USDT", page.Text);
        Assert.DoesNotContain("cex(", page.Text);
    }

    [Fact]
    public async Task The_example_does_not_claim_rules_for_USDT_that_were_on_the_server_before_the_plugin_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        // A stablecoin plugin that was loaded first priced USDT, so the plugin registered nothing for it.
        var plan = ExchangePayDefaultRules.Build(host.Assets.All, ["USDT_USD = 1;\nUSDT_X = USDT_USD * USD_X;"]);
        Assert.Empty(plan.RulesOf("USDT"));

        ScriptWithout(host, "SOL");
        var sol = await RenderAsync(host, Accepting("SOL"), plan: plan);

        Assert.Equal("SOL_X = SOL_USDT * USDT_X; SOL_USDT = cex(SOL_USDT);", sol.TextOf("#ScriptedRates pre"));
        Assert.Equal("The rate of USDT in them comes from default rules that were on this server before ExchangePay's.",
            sol.TextOf("#AnchorElsewhere"));
        // What those rules need is not known here, so nothing is said about it.
        Assert.False(sol.Has("#ExampleThroughBitcoin"));

        host.Rates.Unpriced.Clear();
        ScriptWithout(host, "USDT");
        var usdt = await RenderAsync(host, Accepting("USDT"), plan: plan);

        Assert.False(usdt.Has("#ScriptedRates pre"));
        Assert.Equal("Without a script, USDT gets its rate from the default rules. ExchangePay registered none for it: " +
                     "BTCPay Server's own default rules, or another plugin's, price USDT.", usdt.TextOf("#ExampleElsewhere"));
    }

    [Fact]
    public async Task Beside_other_default_rules_for_the_same_currency_the_plugin_s_are_not_said_to_price_the_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");
        var plan = ExchangePayDefaultRules.Build(host.Assets.All, []);
        var own = ExchangePayDefaultRules.Create(plan);
        // A stablecoin plugin that was loaded after this one: its rules could not be seen when the plugin
        // registered its own, and they come first because they have no order.
        var later = new DefaultRules(["USDT_USD = 0.99;", "USDT_X = USDT_USD * USD_X;"]);
        var others = new ExchangePayDefaultRules.Others([own!, later, new DefaultRules.Recommendation("EUR", "kraken")], own);

        var page = await RenderAsync(host, Accepting("ETH"), plan: plan, others: others);

        // The lines are still the ones the plugin registered, and that is all that is said of them.
        Assert.Equal("Without a script, ETH gets its rate from the default rules. ExchangePay registered these for it:",
            page.TextOf("#ExampleLead"));
        Assert.Equal("USDT_USD = 1; USDT_BTC = USD_BTC; USDT_X = USDT_BTC * BTC_X; ETH_X = ETH_USDT * USDT_X; ETH_USDT = cex(ETH_USDT);",
            page.TextOf("#ScriptedRates pre"));
        Assert.Equal("Other default rules on this server have a rule for USDT as well, so for some pairs BTCPay Server may use " +
                     "one of those instead of one of these.", page.TextOf("#ExampleOthers"));
        Assert.DoesNotContain("which price", page.Text);

        // And it is so: for one US dollar BTCPay Server takes the other plugin's rule.
        var all = new DefaultRulesCollection([own!, later]);
        Assert.Equal("0.99", all.Consolidated.GetRuleFor(CurrencyPair.Parse("USDT_USD")).ToString());
    }

    [Fact]
    public async Task Other_default_rules_count_for_the_currencies_whose_lines_are_shown_and_for_no_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");
        var plan = ExchangePayDefaultRules.Build(host.Assets.All, []);
        var own = ExchangePayDefaultRules.Create(plan);

        // Rules for an asset the example is not about change nothing in it.
        var solana = new ExchangePayDefaultRules.Others([own!, new DefaultRules("SOL_X = other(SOL_X);")], own);
        var untouched = await RenderAsync(host, Accepting("ETH"), plan: plan, others: solana);
        Assert.Equal("Without a script, ETH gets its rate from the default rules. ExchangePay registered these, which price ETH:",
            untouched.TextOf("#ExampleLead"));
        Assert.False(untouched.Has("#ExampleOthers"));

        // Rules for the asset itself and for USDT are both named, the asset first.
        var both = new ExchangePayDefaultRules.Others(
            [new DefaultRules("USDT_EUR = other(USDT_EUR);"), own!, new DefaultRules("ETH_EUR = other(ETH_EUR);") { Order = 20 }], own);
        var named = await RenderAsync(host, Accepting("ETH"), plan: plan, others: both);
        Assert.Equal("Other default rules on this server have a rule for ETH, USDT as well, so for some pairs BTCPay Server may use " +
                     "one of those instead of one of these.", named.TextOf("#ExampleOthers"));

        // USDT itself, with other rules for it.
        host.Rates.Unpriced.Clear();
        ScriptWithout(host, "USDT");
        var usdt = await RenderAsync(host, Accepting("USDT"), plan: plan, others: both);
        Assert.Equal("Without a script, USDT gets its rate from the default rules. ExchangePay registered these for it:",
            usdt.TextOf("#ExampleLead"));
        Assert.Equal("USDT_USD = 1; USDT_BTC = USD_BTC; USDT_X = USDT_BTC * BTC_X;", usdt.TextOf("#ScriptedRates pre"));
        Assert.Equal("Other default rules on this server have a rule for USDT as well, so for some pairs BTCPay Server may use " +
                     "one of those instead of one of these.", usdt.TextOf("#ExampleOthers"));
    }

    [Fact]
    public async Task Where_the_rules_of_USDT_are_not_the_plugin_s_other_rules_for_USDT_are_said_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "SOL");
        // The other plugin's rules for USDT were there first, so the plugin registered none for USDT.
        var first = new DefaultRules(["USDT_USD = 1;", "USDT_X = USDT_USD * USD_X;"]);
        var plan = ExchangePayDefaultRules.Build(host.Assets.All, [first.Rules.ToString()]);
        var own = ExchangePayDefaultRules.Create(plan);
        var others = new ExchangePayDefaultRules.Others([first, own!], own);

        var page = await RenderAsync(host, Accepting("SOL"), plan: plan, others: others);

        // No line of USDT is shown, so the lines shown have no rival, and where USDT's rate comes from is said by itself.
        Assert.Equal("Without a script, SOL gets its rate from the default rules. ExchangePay registered these, which price SOL:",
            page.TextOf("#ExampleLead"));
        Assert.Equal("SOL_X = SOL_USDT * USDT_X; SOL_USDT = cex(SOL_USDT);", page.TextOf("#ScriptedRates pre"));
        Assert.True(page.Has("#AnchorElsewhere"));
        Assert.False(page.Has("#ExampleOthers"));
    }

    [Fact]
    public async Task An_asset_whose_rules_did_not_fit_is_not_given_any()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");
        // So many assets before it that the plugin's share of the default rules was full when ETH's turn came.
        var crowd = Enumerable.Range(0, 1000).Select(i => new AssetDefinition($"COIN{i:0000}", "Coin", 8, 8));
        var plan = ExchangePayDefaultRules.Build([.. crowd, .. host.Assets.All], []);
        Assert.Contains("ETH", plan.LeftOut);

        var page = await RenderAsync(host, Accepting("ETH"), plan: plan);

        Assert.False(page.Has("#ScriptedRates pre"));
        Assert.Equal("ExchangePay could register no default rule for ETH, so there is none to show here.", page.TextOf("#NoExample"));
        Assert.False(page.Has("#ExampleLead, #ExampleElsewhere"));
    }

    [Fact]
    public async Task Rules_that_were_not_registered_after_all_are_not_shown_as_registered()
    {
        await using var host = await TestHost.CreateAsync(database);
        ScriptWithout(host, "ETH");
        // The plan had rules for ETH and USDT, and the server did not take the rules as a whole.
        var built = ExchangePayDefaultRules.Build(host.Assets.All, []);
        Assert.NotEmpty(built.RulesOf("ETH"));
        var (plan, rules) = ExchangePayDefaultRules.Register(built with { Rules = [.. built.Rules, "this is no rule"] });
        Assert.Null(rules);

        var page = await RenderAsync(host, Accepting("ETH"), plan: plan);

        Assert.False(page.Has("#ScriptedRates pre"));
        Assert.Equal("ExchangePay could register no default rule for ETH, so there is none to show here.", page.TextOf("#NoExample"));
        Assert.False(page.Has("#ExampleLead, #ExampleElsewhere"));
    }

    [Fact]
    public async Task The_example_is_about_the_first_asset_the_script_leaves_out_and_else_about_the_first_accepted_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = Accepting("USDC", "SOL");
        ScriptWithout(host, "SOL");

        var missing = await OpenAsync(host, store);

        Assert.Equal("SOL", missing.Rates!.Example!.Asset);

        host.Rates.Unpriced.Clear();
        var complete = await OpenAsync(host, store);

        Assert.Equal(missing.Rates.Assets[0], complete.Rates!.Example!.Asset);

        // Without a script the default rules are in force, and nothing has to be copied from them.
        host.Rates.Scripted = false;
        var defaults = await RenderAsync(host, store);

        Assert.Null((await OpenAsync(host, store)).Rates!.Example);
        Assert.False(defaults.Has("#ScriptedRates"));
    }

    /// <summary>
    /// The lines the page shows are meant to be taken over into a script, so they are put into one and given to
    /// BTCPay Server's own rule engine: with a rule for BTC beside them every asset of the plugin gets a rule
    /// that can be worked out, and without one the page's own sentence about BTC is what is missing.
    /// </summary>
    [Fact]
    public async Task What_the_example_shows_prices_the_asset_in_a_script_that_has_a_rule_for_bitcoin()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Rates.Scripted = true;
        var engine = new BTCPayStoreRates(PretendRates.Fetcher(new PretendRateSource("kraken", ("BTC_USD", 50_000m), ("BTC_EUR", 46_000m)),
            new PretendRateSource("cex", ("ETH_USDT", 2_000m))), PretendRates.ServerRules());
        StoreData Scripted(string script)
        {
            var store = new StoreData { Id = Store, StoreName = "Scripted" };
            var blob = store.GetStoreBlob();
            blob.DefaultCurrency = "EUR";
            blob.PrimaryRateSettings = new StoreBlob.RateSettings { RateScripting = true, RateScript = script };
            store.SetStoreBlob(blob);
            return store;
        }

        var shown = 0;
        foreach (var asset in host.Assets.All.Select(a => a.Code))
        {
            var example = (await OpenAsync(host, Accepting(asset))).Rates!.Example!;
            Assert.Equal(asset, example.Asset);
            if (asset == "BTC")
            {
                Assert.Equal(DefaultPricing.Elsewhere, example.Pricing);
                Assert.Empty(example.Rules);
                continue;
            }

            Assert.Equal(DefaultPricing.Registered, example.Pricing);
            shown++;
            var lines = string.Join("\n", example.Rules);
            Assert.Empty(engine.Describe(Scripted("BTC_X = kraken(BTC_X);\n" + lines), [asset]).Unpriced);
            // Without a rule for BTC the same lines stop at BTC: what the sentence under the example says.
            var alone = Assert.Single(engine.Describe(Scripted(lines), [asset]).Unpriced);
            Assert.Equal(RateProblem.NoRule, alone.Problem);
            Assert.Equal(["USD_BTC", "BTC_EUR"], alone.MissingRules);
        }
        Assert.Equal(host.Assets.All.Count - 1, shown);

        // And the rate is the one the default rules give: 2000 USDT, a USDT being a dollar, 50000 of which buy the bitcoin that costs 46000 EUR.
        var eth = (await OpenAsync(host, Accepting("ETH"))).Rates!.Example!;
        var asked = engine.Ask(Scripted("BTC_X = kraken(BTC_X);\n" + string.Join("\n", eth.Rules)), ["ETH"]);
        var answer = await asked["ETH"].WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(answer.Ok);
        Assert.Equal(1_840m, answer.Rate);

        var page = await RenderAsync(host, Accepting("ETH"));
        Assert.Equal("They go through the rate of BTC, so a script that uses them needs a rule for BTC as well.", page.TextOf("#ExampleThroughBitcoin"));
    }

    [Fact]
    public async Task A_check_asks_once_for_every_accepted_asset_and_shows_each_answer()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        host.Rates.Answers["USDT"] = () => Task.FromResult(host.Rates.Priced("USDT", 0.9987m));
        host.Rates.Answers["USDC"] = () => Task.FromResult(new RateAnswer
        {
            Asset = "USDC", Currency = "USD", Problem = RateProblem.NoPrice,
            MissingPrices = [new MissingPrice("cex", "USDC_USDT")], Rule = "cex(USDC_USDT) * 1"
        });

        var model = await CheckAsync(host, Accepting("USDT", "USDC"));

        Assert.NotNull(model.Rates);
        Assert.NotNull(model.Rates.Checked);
        // In the order of the assets, which is the order the page lists them in.
        Assert.Equal(model.Rates.Assets, model.Rates.Checked.Select(a => a.Asset).ToArray());
        var usdt = Assert.Single(model.Rates.Checked, a => a.Asset == "USDT");
        Assert.True(usdt.Ok);
        Assert.Equal(0.9987m, usdt.Rate);
        var usdc = Assert.Single(model.Rates.Checked, a => a.Asset == "USDC");
        Assert.False(usdc.Ok);
        Assert.Equal(RateProblem.NoPrice, usdc.Problem);
        Assert.Equal([new MissingPrice("cex", "USDC_USDT")], usdc.MissingPrices);
        Assert.Equal(10, model.Rates.LimitSeconds);
        var round = Assert.Single(host.Rates.Asked);
        Assert.Equal(["USDC", "USDT"], round.Order().ToArray());
        // The rest of the page is the page: a check is no other view.
        Assert.NotNull(model.Setup);
        Assert.NotNull(model.Accounts);
        Assert.NotNull(model.Deposits);
        Assert.NotNull(model.Load);
    }

    [Theory]
    // Four decimals, and more where fewer than six digits would count otherwise.
    [InlineData("1840", "1840")]
    [InlineData("43210.123456", "43210.1235")]
    [InlineData("12.3456789", "12.3457")]
    [InlineData("1.00004", "1.00004")]
    [InlineData("1.000004", "1")]
    [InlineData("0.99996", "0.99996")]
    [InlineData("0.9998765432", "0.999877")]
    [InlineData("0.92", "0.92")]
    // Far below one unit of the currency a rate is still a rate, and never 0.
    [InlineData("0.00000000000123456789", "0.00000000000123457")]
    [InlineData("0.0000000000000000000000000012", "0.0000000000000000000000000012")]
    public async Task A_rate_is_shown_with_six_digits_that_count_and_never_as_nothing(string rate, string shown)
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var value = decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture);
        host.Rates.Answers["USDT"] = () => Task.FromResult(host.Rates.Priced("USDT", value));

        var page = await RenderAsync(host, Accepting("USDT"), checkRates: true);

        Assert.Equal("true", page.Attribute("#RateResults tr[data-asset='USDT']", "data-rate-ok"));
        Assert.Equal($"1 USDT = {shown} USD", page.TextOf("#RateResults tr[data-asset='USDT'] td:nth-child(2)"));
    }

    [Fact]
    public async Task Every_outcome_of_a_check_is_printed_in_the_row_of_its_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        host.RateCheck.Limit = TimeSpan.FromMilliseconds(300);
        var never = new TaskCompletionSource<RateAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Rates.Answers["USDT"] = () => Task.FromResult(host.Rates.Priced("USDT", 0.9987m));
        host.Rates.Answers["USDC"] = () => Task.FromResult(new RateAnswer
        {
            Asset = "USDC", Currency = "USD", Problem = RateProblem.NoPrice,
            MissingPrices = [new MissingPrice("cex", "USDC_USDT")], FailedSources = ["kraken"], Rule = "cex(USDC_USDT) * 1"
        });
        host.Rates.Answers["ETH"] = () => Task.FromResult(new RateAnswer
        {
            Asset = "ETH", Currency = "USD", Problem = RateProblem.NoRule, MissingRules = ["ETH_USD"], Rule = "ERR_NO_RULE_MATCH(ETH_USD)"
        });
        host.Rates.Answers["SOL"] = () => Task.FromResult(new RateAnswer
        {
            Asset = "SOL", Currency = "USD", Problem = RateProblem.BadRule, Rule = "1 / 0"
        });
        host.Rates.Answers["XRP"] = () => Task.FromException<RateAnswer>(new InvalidOperationException("The source is gone."));
        host.Rates.Answers["LTC"] = () => never.Task;

        var page = await RenderAsync(host, Accepting("USDT", "USDC", "ETH", "SOL", "XRP", "LTC"), checkRates: true)
            .WaitAsync(Patience, TestContext.Current.CancellationToken);

        string Row(string asset) => page.TextOf($"#RateResults tr[data-asset='{asset}'] td:nth-child(2)");
        string? Ok(string asset) => page.Attribute($"#RateResults tr[data-asset='{asset}']", "data-rate-ok");
        Assert.Equal(["USDT", "USDC", "ETH", "SOL", "XRP", "LTC"], page.TextsOf("#RateResults tbody tr td:nth-child(1)"));
        Assert.Equal(("true", "1 USDT = 0.9987 USD"), (Ok("USDT"), Row("USDT")));
        Assert.Equal(("false", "No rate right now. The rate source cex gave no price for USDC_USDT. The rate source kraken could not be asked. " +
                               "The rule that was used: cex(USDC_USDT) * 1"), (Ok("USDC"), Row("USDC")));
        Assert.Equal(("false", "No rate: no rate rule covers ETH_USD. An invoice can't be paid with ETH until the store's rate rules have one. " +
                               "The rule that was used: ERR_NO_RULE_MATCH(ETH_USD)"), (Ok("ETH"), Row("ETH")));
        Assert.Equal(("false", "No rate: the rate rule can't be worked out, or it comes to nothing above zero. The rule that was used: 1 / 0"),
            (Ok("SOL"), Row("SOL")));
        Assert.Equal(("false", "Could not be checked: asking for the rate failed."), (Ok("XRP"), Row("XRP")));
        Assert.Equal(("false", "Could not be checked: no answer within 1 seconds. The rate sources are still being asked, so check again in a moment."),
            (Ok("LTC"), Row("LTC")));
        // Nothing of the failure itself.
        Assert.DoesNotContain("The source is gone", page.Html);
        // After a check the button asks again, and says what a press does.
        Assert.Equal("Check the rates again", page.TextOf("#CheckRates"));
        Assert.Equal("Asks BTCPay Server for the rate of every accepted asset the way a new invoice does, and waits at most 1 seconds for the answers. " +
                     "This page does not ask by itself, because every check sends requests to the rate sources.",
            page.TextOf("#CheckRatesForm .form-text"));

        // Before any check the page has no answers, and the button says so.
        var unasked = await RenderAsync(host, Accepting("USDT", "USDC", "ETH", "SOL", "XRP", "LTC"));
        Assert.False(unasked.Has("#RateResults"));
        Assert.Equal("Check the rates now", unasked.TextOf("#CheckRates"));
    }

    [Fact]
    public async Task A_rate_that_does_not_answer_in_time_is_not_checked_and_keeps_no_other_answer_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        host.RateCheck.Limit = TimeSpan.FromMilliseconds(300);
        var never = new TaskCompletionSource<RateAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Rates.Answers["USDC"] = () => never.Task;
        host.Rates.Answers["USDT"] = () => Task.FromResult(host.Rates.Priced("USDT", 1.0002m));

        var model = await CheckAsync(host, Accepting("USDT", "USDC")).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.NotNull(model.Rates?.Checked);
        var usdt = Assert.Single(model.Rates.Checked, a => a.Asset == "USDT");
        Assert.Equal(1.0002m, usdt.Rate);
        var usdc = Assert.Single(model.Rates.Checked, a => a.Asset == "USDC");
        Assert.Equal(RateProblem.NotChecked, usdc.Problem);
        Assert.True(usdc.TimedOut);
        Assert.Null(usdc.Rate);
        Assert.False(usdc.Ok);
        Assert.Equal(1, model.Rates.LimitSeconds);
        // Nobody cancelled the question: its answer may still come.
        Assert.False(never.Task.IsCompleted);
    }

    [Fact]
    public async Task A_rate_question_that_fails_is_not_checked_and_shows_nothing_of_the_failure()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        host.Rates.Answers["USDC"] = () => Task.FromException<RateAnswer>(
            new InvalidOperationException("GET https://rates.example/v1?apikey=RATE-SOURCE-SECRET-0123456789 failed"));
        var store = Accepting("USDT", "USDC");

        var model = await CheckAsync(host, store);

        Assert.NotNull(model.Rates?.Checked);
        var usdc = Assert.Single(model.Rates.Checked, a => a.Asset == "USDC");
        Assert.Equal(RateProblem.NotChecked, usdc.Problem);
        Assert.False(usdc.TimedOut);
        Assert.Null(usdc.Rule);
        Assert.True(Assert.Single(model.Rates.Checked, a => a.Asset == "USDT").Ok);
        var everything = await EverythingAsync(host, store, checkRates: true);
        Assert.DoesNotContain("RATE-SOURCE-SECRET", everything);
        Assert.DoesNotContain("rates.example", everything);
        Assert.DoesNotContain("RATE-SOURCE-SECRET", host.Logs.Everything);
    }

    [Fact]
    public async Task When_no_rate_can_be_asked_for_at_all_every_asset_is_not_checked()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        host.Rates.AskFails = new InvalidOperationException("The rate fetcher is gone: RATE-SOURCE-SECRET-0123456789");

        var model = await CheckAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Rates?.Checked);
        var usdt = Assert.Single(model.Rates.Checked);
        Assert.Equal(("USDT", RateProblem.NotChecked, false), (usdt.Asset, usdt.Problem, usdt.TimedOut));
        Assert.DoesNotContain("RATE-SOURCE-SECRET", host.Logs.Everything);
    }

    [Fact]
    public async Task A_store_that_accepts_nothing_has_no_rate_to_check()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var model = await CheckAsync(host);

        Assert.NotNull(model.Rates);
        Assert.Empty(model.Rates.Assets);
        Assert.Null(model.Rates.Checked);
        Assert.Empty(host.Rates.Asked);
    }

    [Fact]
    public async Task Rate_rules_that_cannot_be_read_cost_the_page_only_its_rates()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.Rates.DescribeFails = new FormatException("Rule script of the store: RATE-SOURCE-SECRET-0123456789");
        var store = Accepting("USDT");

        var model = await OpenAsync(host, store);

        Assert.Null(model.Rates);
        Assert.NotNull(model.Setup);
        Assert.Empty(model.Setup.Items);
        Assert.NotNull(model.Deposits);
        Assert.Equal(account.Id, Assert.Single(model.Accounts!).Id);
        Assert.Equal("USDT", Assert.Single(model.Load!.Assets!).Asset);
        var note = Assert.Single(host.Logs.Of<UIExchangePayOverviewController>());
        Assert.Equal(LogLevel.Warning, note.Level);
        Assert.Equal($"Store {Store}: the overview could not read the rates (FormatException)", note.Message);
        Assert.DoesNotContain("RATE-SOURCE-SECRET", host.Logs.Everything);
        Assert.DoesNotContain("RATE-SOURCE-SECRET", await EverythingAsync(host, store));
    }

    [Fact]
    public async Task The_rates_come_from_BTCPay_Server_s_own_fetcher_with_the_store_s_rules()
    {
        // The whole way an invoice goes: the store's rules, BTCPay Server's rule engine and rate fetcher,
        // and rate sources that are pretend ones here.
        var rates = new BTCPayStoreRates(
            PretendRates.Fetcher(new PretendRateSource("kraken", ("BTC_USD", 50_000m), ("BTC_EUR", 46_000m)), new PretendRateSource("cex")),
            PretendRates.ServerRules());
        await using var host = await TestHost.CreateAsync(database, configure: services => services.AddSingleton<IStoreRates>(rates));
        await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("ETH", "ethereum", "ETH"));
        var store = Accepting("USDT", "ETH");
        var blob = store.GetStoreBlob();
        blob.DefaultCurrency = "EUR";
        store.SetStoreBlob(blob);

        var opened = await OpenAsync(host, store);
        var model = await CheckAsync(host, store);

        Assert.NotNull(opened.Rates);
        Assert.Equal("EUR", opened.Rates.Currency);
        Assert.False(opened.Rates.Scripted);
        Assert.Empty(opened.Rates.Unpriced);
        Assert.NotNull(model.Rates?.Checked);
        var usdt = Assert.Single(model.Rates.Checked, a => a.Asset == "USDT");
        Assert.True(usdt.Ok);
        Assert.Equal(0.92m, usdt.Rate);
        // No source has the market of the other asset: the page says which source lacks which price.
        var eth = Assert.Single(model.Rates.Checked, a => a.Asset == "ETH");
        Assert.Equal(RateProblem.NoPrice, eth.Problem);
        Assert.Equal([new MissingPrice("cex", "ETH_USDT")], eth.MissingPrices);
    }

    // ---- Deposits ---------------------------------------------------------------------------------

    [Fact]
    public async Task Deposits_that_wait_for_a_decision_are_counted_as_the_deposits_page_lists_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var other = await host.AddAccountAsync(Other);
        var first = await StrayAsync(host, account, "dep-1");
        await StrayAsync(host, account, "dep-2");
        await StrayAsync(host, account, "dep-3");
        await StrayAsync(host, other, "dep-other");
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, first.Id, true));

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        // Not the one that was set aside, and not the other store's.
        Assert.Equal(2, model.Deposits.Waiting);
        Assert.Equal(0, model.Deposits.Unfinished);
        Assert.Empty(model.Deposits.Newest);
        // The number is a link to the list it counts, so the two must agree.
        var list = await Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices,
            host.Assets, host.Time, host.Names, new PlainLocalizer()), Store).Deposits();
        var deposits = Pages.Model<DepositsViewModel>(list);
        Assert.Equal(DepositLists.Open, deposits.Show);
        Assert.Equal(model.Deposits.Waiting, deposits.OpenCount);
        Assert.Equal(model.Deposits.Waiting, deposits.Deposits.Count);
    }

    [Fact]
    public async Task A_deposit_credited_before_the_exchange_finished_it_is_listed_until_it_is_final()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((0, 1, 0), (model.Deposits.Waiting, model.Deposits.Unfinished, model.Deposits.NotFollowed));
        var row = Assert.Single(model.Deposits.Newest);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Equal("Main account", row.AccountLabel);
        Assert.Equal("Binance", row.ExchangeName);
        Assert.Equal(("USDT", 40m), (row.Asset, row.Amount));
        Assert.Equal(DepositState.Processing, row.State);
        Assert.False(row.PaymentBehind);
        Assert.True(row.Followed);
        Assert.Equal(deposit.FirstSeen, row.FirstSeen);

        // The exchange finishes it, the watcher brings the payment up to date: nothing is left to say.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Settled, timestamp: deposit.Timestamp));
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        var after = await OpenAsync(host, Accepting("USDT"));
        Assert.NotNull(after.Deposits);
        Assert.Equal((0, 0, 0), (after.Deposits.Waiting, after.Deposits.Unfinished, after.Deposits.NotFollowed));
        Assert.Empty(after.Deposits.Newest);
    }

    [Fact]
    public async Task A_deposit_that_was_final_when_it_was_credited_is_not_listed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Settled);

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((0, 0, 0), (model.Deposits.Waiting, model.Deposits.Unfinished, model.Deposits.NotFollowed));
    }

    [Fact]
    public async Task An_unfinished_deposit_the_server_no_longer_asks_about_is_told_apart()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Held);
        Assert.True((await OpenAsync(host)).Deposits!.Newest.Single().Followed);

        // The time the watcher follows a deposit for is over.
        host.Advance(DepositFollowPolicy.FollowLimit);

        var model = await OpenAsync(host);
        Assert.NotNull(model.Deposits);
        Assert.Equal((1, 1), (model.Deposits.Unfinished, model.Deposits.NotFollowed));
        var row = Assert.Single(model.Deposits.Newest);
        Assert.False(row.Followed);
        Assert.Equal(DepositState.Held, row.State);
    }

    [Fact]
    public async Task An_unfinished_deposit_on_an_account_whose_key_was_refused_is_not_followed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, account.Id);

        var model = await OpenAsync(host);

        Assert.NotNull(model.Deposits);
        Assert.Equal((1, 1), (model.Deposits.Unfinished, model.Deposits.NotFollowed));
        Assert.False(Assert.Single(model.Deposits.Newest).Followed);
    }

    [Fact]
    public async Task Another_store_s_unfinished_deposits_are_not_this_store_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var other = await host.AddAccountAsync(Other);
        await CreditedAsync(host, other, "inv-other", "dep-other", DepositState.Pending, Other);

        var model = await OpenAsync(host);

        Assert.NotNull(model.Deposits);
        Assert.Equal((0, 0, 0), (model.Deposits.Waiting, model.Deposits.Unfinished, model.Deposits.NotFollowed));
        Assert.DoesNotContain("inv-other", await EverythingAsync(host));
    }

    [Fact]
    public async Task Many_unfinished_deposits_are_counted_in_full_and_listed_newest_first_up_to_a_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        const int more = OverviewService.MaxUnfinishedListed + 4;
        await using (var db = database.CreateContext())
        {
            for (var i = 1; i <= more; i++)
            {
                var copy = await db.Deposits.AsNoTracking().SingleAsync(d => d.Id == deposit.Id);
                copy.Id = "copy-" + i.ToString("D2");
                copy.DepositId = "dep-copy-" + i;
                copy.InvoiceId = "inv-copy-" + i;
                // Older than the one the exchange reported, each a minute more.
                copy.FirstSeen = deposit.FirstSeen.AddMinutes(-i);
                db.Deposits.Add(copy);
            }
            await db.SaveChangesAsync();
        }

        var model = await OpenAsync(host);

        Assert.NotNull(model.Deposits);
        Assert.Equal(more + 1, model.Deposits.Unfinished);
        Assert.Equal(0, model.Deposits.NotFollowed);
        Assert.Equal(OverviewService.MaxUnfinishedListed, model.Deposits.Newest.Count);
        Assert.Equal(deposit.Id, model.Deposits.Newest[0].Id);
        Assert.Equal("copy-01", model.Deposits.Newest[1].Id);
        Assert.Equal("copy-" + (OverviewService.MaxUnfinishedListed - 1).ToString("D2"), model.Deposits.Newest[^1].Id);
        // The link under the rows leads to the list that holds all of them, under the name it has there.
        var page = await RenderAsync(host);
        Assert.Equal($"These are the newest {OverviewService.MaxUnfinishedListed}. All of them are in the list \"Waiting for the exchange\"", page.TextOf("#UnfinishedMore"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits?show={DepositLists.Unfinished}", page.Attribute("#UnfinishedMore a", "href"));
        var list = Pages.Model<DepositsViewModel>(await Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader,
            host.Invoices, host.Assets, host.Time, host.Names, new PlainLocalizer()), Store).Deposits(DepositLists.Unfinished));
        Assert.Equal(DepositLists.Unfinished, list.Show);
        Assert.Equal(model.Deposits.Unfinished, list.UnfinishedCount);
        Assert.Equal(model.Deposits.Unfinished, list.Total);
    }

    [Theory]
    [InlineData(DepositState.Pending, "Not credited by the exchange yet")]
    [InlineData(DepositState.Processing, "Credited, not final yet")]
    [InlineData(DepositState.Held, "Held by the exchange until the account's owner acts")]
    public async Task The_row_of_an_unfinished_deposit_says_how_it_stands_at_the_exchange(DepositState state, string said)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", state);

        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.Equal(said, StateOf(page, deposit));
        var row = page.Part($"#UnfinishedRows tr[data-deposit-id='{deposit.Id}']");
        Assert.Equal("Main account Binance", row.TextOf("td:nth-child(2)"));
        Assert.Equal("40 USDT", row.TextOf("td:nth-child(3)"));
        Assert.Equal("inv-1", row.TextOf("td:nth-child(5)"));
        // The same words as in the list of the deposits page, and the time the watcher stops at.
        Assert.Equal("Asks the exchange about it until " + Printed(deposit.FirstSeen + DepositFollowPolicy.FollowLimit), row.TextOf("td:nth-child(6)"));
        Assert.Null(row.Attribute("td:nth-child(6)", "class"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits/{deposit.Id}", row.Attribute("td:nth-child(7) a", "href"));
        Assert.Empty(page.DeadEnds);
    }

    [Fact]
    public async Task A_deposit_the_exchange_finished_stays_listed_until_the_invoice_s_payment_has_followed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await BehindAsync(host, account, "inv-1", "dep-1", DepositState.Settled);

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((1, 0), (model.Deposits.Unfinished, model.Deposits.NotFollowed));
        var row = Assert.Single(model.Deposits.Newest);
        Assert.Equal((deposit.Id, DepositState.Settled), (row.Id, row.State));
        Assert.True(row.PaymentBehind);
        Assert.True(row.Followed);
        // The watcher reads the account for it, and every read tries the payment again.
        Assert.Equal("Final at the exchange; the invoice's payment is being brought up to date",
            StateOf(await RenderAsync(host, Accepting("USDT")), deposit));

        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();

        Assert.Equal("Settled", (await host.DepositAsync("dep-1")).PaymentStatus);
        var after = await OpenAsync(host, Accepting("USDT"));
        Assert.NotNull(after.Deposits);
        Assert.Equal(0, after.Deposits.Unfinished);
        Assert.False((await RenderAsync(host, Accepting("USDT"))).Has("#UnfinishedDeposits, #UnfinishedRows"));
    }

    [Fact]
    public async Task A_deposit_the_exchange_rejected_after_it_was_credited_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await BehindAsync(host, account, "inv-1", "dep-1", DepositState.Failed);

        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        var row = Assert.Single(model.Deposits.Newest);
        Assert.Equal((DepositState.Failed, true, true), (row.State, row.PaymentBehind, row.Followed));
        // The money is not on the account, and the invoice still shows it as paid: nothing about that is "finished".
        Assert.Equal("Rejected or returned by the exchange; the invoice still counts its payment, and that is being corrected",
            StateOf(page, deposit));
        Assert.DoesNotContain("Finished at the exchange", page.Text);
    }

    [Theory]
    [InlineData(DepositState.Settled, "Final at the exchange; the invoice's payment still has to be brought up to date")]
    [InlineData(DepositState.Failed, "Rejected or returned by the exchange; the invoice still counts its payment")]
    [InlineData(DepositState.Held, "Held by the exchange until the account's owner acts")]
    public async Task What_the_server_no_longer_does_by_itself_is_not_said_to_be_under_way(DepositState state, string said)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = state == DepositState.Held
            ? await CreditedAsync(host, account, "inv-1", "dep-1", state)
            : await BehindAsync(host, account, "inv-1", "dep-1", state);
        // The invoice is over, and so is the time the watcher follows a deposit for: nothing reads the
        // account for it any more.
        await StopWatchingAsync(host);
        host.Advance(DepositFollowPolicy.FollowLimit);

        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.Equal(said, StateOf(page, deposit));
        Assert.DoesNotContain("is being", StateOf(page, deposit));
        Assert.Equal($"Makes no read for its sake: it first read the deposit {DepositFollowPolicy.FollowLimit.Days} days ago or earlier.", OutlookOf(page, deposit));
        Assert.Equal("text-warning", page.Attribute($"#UnfinishedRows tr[data-deposit-id='{deposit.Id}'] td:nth-child(6)", "class"));
        Assert.Equal("For 1 of them the server makes no such read any more. A read of the account for an invoice that can be paid there " +
                     "still asks about such a deposit when it reaches back to it. " +
                     "Each of them can be read again on its own page while the store has the account with a working key.",
            page.TextOf("#NotFollowed"));
        // What is promised is what the deposit's page offers, also for a deposit the exchange has finished:
        // there a read brings the invoice's payment in line.
        Assert.Equal("Read this deposit again", (await RenderDepositAsync(host, deposit)).TextOf("#ReadAgainSubmit"));
        // And not without a key that works.
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        Assert.False((await RenderDepositAsync(host, deposit)).Has("#ReadAgainSubmit"));
    }

    [Fact]
    public async Task The_sentence_above_the_unfinished_deposits_holds_for_one_the_exchange_has_finished()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await BehindAsync(host, account, "inv-1", "dep-1", DepositState.Settled);

        var page = await RenderAsync(host, Accepting("USDT"));

        // The deposit is final; what is not is the payment it made on the invoice.
        Assert.Equal("1 deposit(s) of an invoice wait for an answer of the exchange: " +
                     "what the invoice gets for such a deposit can still change, because the exchange had not finished the deposit when it was " +
                     "last read, or the payment on record is not the one that the exchange's last answer calls for. Only a read of the account " +
                     "that returns the deposit changes what is recorded. The server makes such a read " +
                     $"about every {(int)DepositFollowPolicy.FollowInterval.TotalMinutes} minutes during the {DepositFollowPolicy.FollowLimit.Days} days " +
                     $"after it first read the deposit, as long as the exchange dates the deposit within the last {DepositFollowPolicy.FollowReach.Days} days " +
                     "and a key of the account works.",
            page.TextOf("#UnfinishedDeposits"));
        Assert.Equal("#UnfinishedRows", page.Attribute("#UnfinishedDeposits a", "href"));
        Assert.False(page.Has("#NotFollowed"));
    }

    [Fact]
    public async Task A_deposit_is_called_followed_exactly_when_the_watcher_reads_its_account_for_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        string[] cases = ["Followed", "Seen too long ago", "Dated too far back", "Key refused", "Removed"];
        var accounts = new List<TestAccount>();
        foreach (var label in cases)
            accounts.Add(await host.AddAccountAsync(Store, label: label));
        // Every invoice gets an account of its own, and its deposit arrives there before the exchange has finished it.
        for (var i = 0; i < accounts.Count; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + i);
            accounts.Single(a => a.AccountKey == reservation.AccountKey).Exchange.Put(host.Deposit("dep-" + i, 40m, state: DepositState.Pending));
        }
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposits = await host.AllDepositsAsync();
        Assert.Equal(accounts.Count, deposits.Count);
        Assert.All(deposits, d => Assert.NotNull(d.InvoiceId));
        DepositData On(string label) => deposits.Single(d => d.AccountKey == accounts.Single(a => a.View.Label == label).AccountKey);
        TestAccount Account(string label) => accounts.Single(a => a.View.Label == label);

        // From here on only the unfinished deposits make the watcher read an account.
        await StopWatchingAsync(host);
        await using (var db = database.CreateContext())
        {
            var (old, far) = (On("Seen too long ago").Id, On("Dated too far back").Id);
            var seen = host.Now - DepositFollowPolicy.FollowLimit;
            await db.Deposits.Where(d => d.Id == old).ExecuteUpdateAsync(s => s.SetProperty(d => d.FirstSeen, seen));
            var dated = host.Now - DepositFollowPolicy.FollowReach - TimeSpan.FromSeconds(1);
            await db.Deposits.Where(d => d.Id == far).ExecuteUpdateAsync(s => s.SetProperty(d => d.Timestamp, dated));
        }
        Account("Key refused").Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, Account("Key refused").Id);
        Assert.True((await host.Accounts.DeleteAsync(Store, Account("Removed").Id)).Ok);
        // The watcher keeps its list of unfinished deposits for a moment.
        host.Advance(DepositWatcher.UnfinishedListAge + TimeSpan.FromSeconds(1));

        var targets = await host.Watcher.LoadTargetsAsync();
        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal(cases.Length, model.Deposits.Newest.Count);
        foreach (var row in model.Deposits.Newest)
        {
            var deposit = deposits.Single(d => d.Id == row.Id);
            var read = targets.Any(t => t.AccountKey == deposit.AccountKey && t.Unfinished is { } window &&
                                        window.Assets.Contains(deposit.Asset) && window.From <= deposit.FirstSeen);
            Assert.True(read == row.Followed, $"{cases.Single(c => On(c).Id == row.Id)}: the watcher reads for it: {read}, the page says: {row.Followed}");
        }
        Assert.True(model.Deposits.Newest.Single(r => r.Id == On("Followed").Id).Followed);
        Assert.All(cases.Skip(1), label => Assert.False(model.Deposits.Newest.Single(r => r.Id == On(label).Id).Followed));
        Assert.Equal((cases.Length, cases.Length - 1), (model.Deposits.Unfinished, model.Deposits.NotFollowed));

        // The deposit on the account the store removed is still the store's: named by its exchange alone.
        var removed = model.Deposits.Newest.Single(r => r.Id == On("Removed").Id);
        Assert.Null(removed.AccountLabel);
        Assert.Equal("Binance", removed.ExchangeName);
        var page = await RenderAsync(host, Accepting("USDT"));
        Assert.Equal("Binance", page.TextOf($"#UnfinishedRows tr[data-deposit-id='{removed.Id}'] td:nth-child(2)"));
        Assert.All(cases, label => Assert.Equal("Not credited by the exchange yet", StateOf(page, On(label))));
        // Every row gives the reason in the words of the deposits page's list.
        Assert.Equal("Asks the exchange about it until " + Printed(On("Followed").FirstSeen + DepositFollowPolicy.FollowLimit), OutlookOf(page, On("Followed")));
        Assert.Equal($"Makes no read for its sake: it first read the deposit {DepositFollowPolicy.FollowLimit.Days} days ago or earlier.", OutlookOf(page, On("Seen too long ago")));
        Assert.Equal($"Makes no read for its sake: the exchange dates the deposit more than {DepositFollowPolicy.FollowReach.Days} days back.", OutlookOf(page, On("Dated too far back")));
        Assert.Equal("Makes no read for its sake: no key of the account works.", OutlookOf(page, On("Key refused")));
        Assert.Equal("Makes no read for its sake: no key of the account works.", OutlookOf(page, On("Removed")));
        Assert.StartsWith($"For {cases.Length - 1} of them the server makes no such read any more.", page.TextOf("#NotFollowed"));
        // "Each of them can be read again on its own page while the store has the account with a working key."
        Assert.EndsWith("Each of them can be read again on its own page while the store has the account with a working key.", page.TextOf("#NotFollowed"));
        foreach (var label in cases)
        {
            var offered = (await RenderDepositAsync(host, On(label))).Has("#ReadAgainSubmit");
            Assert.True(offered == label is not ("Key refused" or "Removed"), $"{label}: the deposit's page offers the read: {offered}");
        }
    }

    [Fact]
    public async Task A_deposit_whose_payment_is_behind_is_called_followed_exactly_when_the_watcher_brings_the_payment_up_to_date()
    {
        await using var host = await TestHost.CreateAsync(database);
        string[] cases = ["Followed", "Seen too long ago", "Dated too far back", "Key refused", "Removed"];
        var accounts = new List<TestAccount>();
        foreach (var label in cases)
            accounts.Add(await host.AddAccountAsync(Store, label: label));
        // Every invoice gets an account of its own, and its deposit is credited there before it is final.
        for (var i = 0; i < accounts.Count; i++)
        {
            var reservation = await host.ReserveAsync(Store, "inv-" + i);
            accounts.Single(a => a.AccountKey == reservation.AccountKey).Exchange.Put(host.Deposit("dep-" + i, 40m, state: DepositState.Processing));
        }
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        // The exchange finishes every one of them at a moment when the invoice's payment can't be written.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        foreach (var credited in await host.AllDepositsAsync())
        {
            accounts.Single(a => a.AccountKey == credited.AccountKey).Exchange
                .Put(host.Deposit(credited.DepositId, 40m, state: DepositState.Settled, timestamp: credited.Timestamp));
        }
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        host.Payments.Failure = null;
        var deposits = await host.AllDepositsAsync();
        Assert.Equal(accounts.Count, deposits.Count);
        Assert.All(deposits, d => Assert.Equal((DepositState.Settled, "Processing"), (d.State, d.PaymentStatus)));
        DepositData On(string label) => deposits.Single(d => d.AccountKey == accounts.Single(a => a.View.Label == label).AccountKey);
        TestAccount Account(string label) => accounts.Single(a => a.View.Label == label);

        // From here on only these deposits make the watcher read an account.
        await StopWatchingAsync(host);
        await using (var db = database.CreateContext())
        {
            var (old, far) = (On("Seen too long ago").Id, On("Dated too far back").Id);
            var seen = host.Now - DepositFollowPolicy.FollowLimit;
            await db.Deposits.Where(d => d.Id == old).ExecuteUpdateAsync(s => s.SetProperty(d => d.FirstSeen, seen));
            var dated = host.Now - DepositFollowPolicy.FollowReach - TimeSpan.FromSeconds(1);
            await db.Deposits.Where(d => d.Id == far).ExecuteUpdateAsync(s => s.SetProperty(d => d.Timestamp, dated));
        }
        Account("Key refused").Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, Account("Key refused").Id);
        Assert.True((await host.Accounts.DeleteAsync(Store, Account("Removed").Id)).Ok);
        // The watcher keeps its list of unfinished deposits for a moment.
        host.Advance(DepositWatcher.UnfinishedListAge + TimeSpan.FromSeconds(1));

        var targets = await host.Watcher.LoadTargetsAsync();
        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((cases.Length, cases.Length - 1), (model.Deposits.Unfinished, model.Deposits.NotFollowed));
        Assert.Equal(cases.Length, model.Deposits.Newest.Count);
        foreach (var row in model.Deposits.Newest)
        {
            var deposit = deposits.Single(d => d.Id == row.Id);
            Assert.True(row.PaymentBehind);
            var read = targets.Any(t => t.AccountKey == deposit.AccountKey && t.Unfinished is { } window &&
                                        window.Assets.Contains(deposit.Asset) && window.From <= deposit.FirstSeen);
            Assert.True(read == row.Followed, $"{cases.Single(c => On(c).Id == row.Id)}: the watcher reads for it: {read}, the page says: {row.Followed}");
        }
        Assert.Equal("Final at the exchange; the invoice's payment is being brought up to date", StateOf(page, On("Followed")));
        Assert.All(cases.Skip(1), label => Assert.Equal(
            "Final at the exchange; the invoice's payment still has to be brought up to date",
            StateOf(page, On(label))));
        Assert.StartsWith("Asks the exchange about it until ", OutlookOf(page, On("Followed")));
        Assert.All(cases.Skip(1), label => Assert.StartsWith("Makes no read for its sake: ", OutlookOf(page, On(label))));
        Assert.StartsWith($"For {cases.Length - 1} of them the server makes no such read any more.", page.TextOf("#NotFollowed"));

        // And so it is: the next pass of the watcher brings up to date the one payment the page said it would.
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();

        var after = await host.AllDepositsAsync();
        Assert.Equal("Settled", after.Single(d => d.Id == On("Followed").Id).PaymentStatus);
        Assert.All(cases.Skip(1), label => Assert.Equal("Processing", after.Single(d => d.Id == On(label).Id).PaymentStatus));
        var later = await OpenAsync(host, Accepting("USDT"));
        Assert.NotNull(later.Deposits);
        Assert.Equal((cases.Length - 1, cases.Length - 1), (later.Deposits.Unfinished, later.Deposits.NotFollowed));
    }

    [Fact]
    public async Task Deposits_that_arrive_while_the_page_is_put_together_do_not_make_a_part_larger_than_the_whole()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Pending);
        // The page counts the deposits nobody decided about, the ones without a payment, the unfinished ones,
        // and then the ones of them the watcher makes no read for. Between the last two, two more arrive
        // that the watcher leaves alone.
        var interrupted = new InterruptedDatabase(database, after: 3, async () =>
        {
            await using var db = database.CreateContext();
            foreach (var n in new[] { 2, 3 })
            {
                var copy = await db.Deposits.AsNoTracking().SingleAsync(d => d.Id == deposit.Id);
                copy.Id = "arrived-meanwhile-" + n;
                copy.DepositId = "dep-" + n;
                copy.InvoiceId = "inv-" + n;
                copy.FirstSeen = deposit.FirstSeen - DepositFollowPolicy.FollowLimit;
                db.Deposits.Add(copy);
            }
            await db.SaveChangesAsync();
        });
        var overview = new OverviewService(interrupted, new DepositQueries(interrupted, host.Time), host.PushHub);

        var result = await overview.DepositsAsync(Store, await host.Accounts.ListAsync(Store));

        Assert.Equal(3, (await host.AllDepositsAsync()).Count);
        Assert.Equal(2, await host.DepositQueries.CountLeftAloneAsync(Store, DepositNeed.Read));
        // "For 2 of them" would not be true of one.
        Assert.Equal((1, 1), (result.Unfinished, result.NotFollowed));
    }

    /// <summary>A deposit the rules gave to an invoice while BTCPay Server could not be written. The fault is over.</summary>
    private static async Task<DepositData> OwedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled)
    {
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        var deposit = await CreditedAsync(host, account, invoiceId, id, state);
        host.Payments.Failure = null;
        Assert.Null(deposit.PaymentId);
        Assert.Empty(host.Payments.Payments);
        return deposit;
    }

    private static string UnwrittenSentence(int count) =>
        $"{count} deposit(s) of an invoice wait for their payment: such a deposit is final at the exchange, and this server has no record of " +
        "its payment on the invoice. The payment is written from what is stored: the server tries that by itself during the " +
        $"{DepositFollowPolicy.FollowLimit.Days} days after it first read the deposit, and the deposit's page offers it at any time.";

    [Theory]
    [InlineData(DepositState.Settled)]
    [InlineData(DepositState.Failed)]
    public async Task A_deposit_whose_payment_was_never_written_is_counted_with_a_link_to_its_list(DepositState state)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", state);
        // The invoice is over: no read returns the deposit any more.
        await StopWatchingAsync(host);

        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((0, 1, 0, 0), (model.Deposits.Waiting, model.Deposits.Unwritten, model.Deposits.UnwrittenLeftAlone, model.Deposits.Unfinished));
        Assert.Equal(UnwrittenSentence(1), page.TextOf("#UnwrittenDeposits"));
        Assert.False(page.Has("#UnwrittenLeftAlone"));
        // It is not among the deposits that wait for the exchange: nothing about it is asked there.
        Assert.False(page.Has("#UnfinishedDeposits, #UnfinishedRows"));
        // The number is a link to the list it counts, so the two must agree.
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits?show={DepositLists.Unwritten}", page.Attribute("#UnwrittenDeposits a", "href"));
        var list = Pages.Model<DepositsViewModel>(await Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader,
            host.Invoices, host.Assets, host.Time, host.Names, new PlainLocalizer()), Store).Deposits(DepositLists.Unwritten));
        Assert.Equal(DepositLists.Unwritten, list.Show);
        Assert.Equal(model.Deposits.Unwritten, list.UnwrittenCount);
        Assert.Equal(deposit.Id, Assert.Single(list.Deposits).Id);
        Assert.Empty(page.DeadEnds);

        // And the server does try by itself, as the page says.
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();

        Assert.NotNull((await host.DepositAsync("dep-1")).PaymentId);
        var after = await OpenAsync(host, Accepting("USDT"));
        Assert.NotNull(after.Deposits);
        Assert.Equal((0, 0), (after.Deposits.Unwritten, after.Deposits.UnwrittenLeftAlone));
        Assert.False((await RenderAsync(host, Accepting("USDT"))).Has("#UnwrittenDeposits"));
    }

    [Fact]
    public async Task A_payment_the_server_no_longer_tries_to_write_is_told_apart_until_a_person_writes_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var old = await host.AddAccountAsync(Store, label: "Second");
        var first = await host.ReserveAsync(Store, "inv-1");
        var second = await host.ReserveAsync(Store, "inv-2");
        Assert.NotEqual(first.AccountKey, second.AccountKey);
        // Two deposits arrive while BTCPay Server cannot be written.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        foreach (var (reservation, id) in new[] { (first, "dep-1"), (second, "dep-2") })
            new[] { account, old }.Single(a => a.AccountKey == reservation.AccountKey).Exchange.Put(host.Deposit(id, 40m));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        await StopWatchingAsync(host);
        // The fault lasts until the time the server tries by itself is over for the first of them.
        var deposit = await host.DepositAsync("dep-1");
        await using (var db = database.CreateContext())
        {
            var seen = host.Now - DepositFollowPolicy.FollowLimit;
            await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.FirstSeen, seen));
        }
        host.Payments.Failure = null;

        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((2, 1), (model.Deposits.Unwritten, model.Deposits.UnwrittenLeftAlone));
        Assert.Equal(UnwrittenSentence(2) + " For 1 of them that time is over. A read of the account for an invoice that can be paid there still " +
                     "tries when it returns such a deposit. Otherwise the payment is written only when you open the deposit and write it there.",
            page.TextOf("#UnwrittenDeposits"));
        Assert.Equal("text-warning", page.Attribute("#UnwrittenLeftAlone", "class"));

        // And so it is: the watcher writes the payment of the second one and leaves the first.
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();

        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        Assert.NotNull((await host.DepositAsync("dep-2")).PaymentId);
        var left = await OpenAsync(host, Accepting("USDT"));
        Assert.NotNull(left.Deposits);
        Assert.Equal((1, 1), (left.Deposits.Unwritten, left.Deposits.UnwrittenLeftAlone));
        // The deposit's page offers what the overview points to, and that ends it.
        Assert.Equal("Write the payment now", (await RenderDepositAsync(host, deposit)).TextOf("#WritePaymentSubmit"));
        Assert.Equal(PaymentWriteOutcome.Written, (await host.DepositDecisions.WritePaymentAsync(Store, deposit.Id)).Outcome);
        Assert.False((await RenderAsync(host, Accepting("USDT"))).Has("#UnwrittenDeposits"));
    }

    [Fact]
    public async Task The_unfinished_deposits_are_the_ones_the_deposits_page_lists_as_waiting_for_the_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var template = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Settled);
        // Every state, with every payment on record and with none.
        await using (var db = database.CreateContext())
        {
            var n = 0;
            foreach (var state in Enum.GetValues<DepositState>())
            foreach (var status in new RecordedPaymentStatus?[] { null, RecordedPaymentStatus.Settled, RecordedPaymentStatus.Processing, RecordedPaymentStatus.Unaccounted })
            {
                n++;
                var row = await db.Deposits.AsNoTracking().SingleAsync(d => d.Id == template.Id);
                row.Id = "row-" + n.ToString("D2");
                row.DepositId = "copy-" + n;
                row.InvoiceId = "inv-copy-" + n;
                row.State = state;
                row.PaymentId = status is null ? null : "payment-" + n;
                row.PaymentStatus = status?.ToString();
                row.FirstSeen = template.FirstSeen.AddMinutes(-n);
                db.Deposits.Add(row);
            }
            await db.SaveChangesAsync();
        }
        var stored = await host.AllDepositsAsync();
        var waiting = stored.Where(d => DepositOutlook.NeedOf(d) == DepositNeed.Read).OrderByDescending(d => d.FirstSeen).Select(d => d.Id).ToArray();
        // Among them: what the exchange took back after the invoice had counted it, and what it finished
        // after the invoice had been told that nothing counts.
        Assert.Contains(stored, d => d is { State: DepositState.Failed, PaymentStatus: "Settled" } && waiting.Contains(d.Id));
        Assert.Contains(stored, d => d is { State: DepositState.Settled, PaymentStatus: "Unaccounted" } && waiting.Contains(d.Id));
        Assert.InRange(waiting.Length, 2, OverviewService.MaxUnfinishedListed);

        var model = await OpenAsync(host, Accepting("USDT"));
        var list = Pages.Model<DepositsViewModel>(await Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader,
            host.Invoices, host.Assets, host.Time, host.Names, new PlainLocalizer()), Store).Deposits(DepositLists.Unfinished));

        Assert.NotNull(model.Deposits);
        Assert.Equal(waiting, model.Deposits.Newest.Select(d => d.Id));
        Assert.Equal(waiting.Length, model.Deposits.Unfinished);
        Assert.Equal(DepositLists.Unfinished, list.Show);
        Assert.Equal(model.Deposits.Unfinished, list.UnfinishedCount);
        Assert.Equal(waiting, list.Deposits.Select(d => d.Id));
        // And each of them reads on both pages as the same thing the server does.
        Assert.All(model.Deposits.Newest, row => Assert.Equal(list.Deposits.Single(d => d.Id == row.Id).Outlook, row.Outlook));
        var page = await RenderAsync(host, Accepting("USDT"));
        Assert.Equal($"{waiting.Length} deposit(s) of an invoice wait for an answer of the exchange", page.TextOf("#UnfinishedDeposits a"));
        Assert.Equal(waiting, page.Parts("#UnfinishedRows tbody tr").Select(row => row.Attribute("data-deposit-id")));
    }

    [Fact]
    public async Task A_deposit_that_only_a_read_for_an_invoice_still_reaches_is_not_said_to_be_left_alone()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await BehindAsync(host, account, "inv-1", "dep-1", DepositState.Settled);
        // The time the watcher reads the account for the sake of the deposit is over. The invoice it was
        // credited to is older still and can still be paid on the account.
        await using (var db = database.CreateContext())
        {
            var seen = host.Now - DepositFollowPolicy.FollowLimit - TimeSpan.FromDays(1);
            await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.FirstSeen, seen).SetProperty(d => d.Timestamp, seen));
            var asked = seen - TimeSpan.FromHours(1);
            await db.Reservations.Where(r => r.InvoiceId == "inv-1").ExecuteUpdateAsync(s => s.SetProperty(r => r.From, asked));
        }

        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Deposits);
        Assert.Equal((1, 1), (model.Deposits.Unfinished, model.Deposits.NotFollowed));
        var row = Assert.Single(model.Deposits.Newest);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, true, DepositLeftAlone.FirstReadTooLongAgo), row.Outlook);
        Assert.Equal("Final at the exchange; the invoice's payment is being brought up to date", StateOf(page, deposit));
        Assert.Equal($"Makes no read for its sake: it first read the deposit {DepositFollowPolicy.FollowLimit.Days} days ago or earlier. " +
                     "Its reads of the account for an invoice that can be paid there still ask about it.", OutlookOf(page, deposit));
        Assert.Null(page.Attribute($"#UnfinishedRows tr[data-deposit-id='{deposit.Id}'] td:nth-child(6)", "class"));
        Assert.StartsWith("For 1 of them the server makes no such read any more. A read of the account for an invoice that can be paid there " +
                          "still asks about such a deposit when it reaches back to it.", page.TextOf("#NotFollowed"));

        // And so it is: the next read for the invoice brings the payment up to date.
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();

        Assert.Equal("Settled", (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    // ---- Accounts ---------------------------------------------------------------------------------

    [Fact]
    public async Task Every_account_has_a_row_with_its_state_and_when_it_was_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var enabled = await host.AddAccountAsync(Store, label: "First");
        var disabled = await host.AddAccountAsync(Store, enabled: false, label: "Second");
        var elsewhere = await host.AddAccountAsync(Store, exchange: "bybit", label: "Third");
        await host.AddAccountAsync(Other, label: "Not of this store");
        var connectedAt = host.Now;
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        var model = await OpenAsync(host, Accepting("USDT"));

        Assert.NotNull(model.Accounts);
        Assert.Equal(["First", "Second", "Third"], model.Accounts.Select(a => a.Label).ToArray());
        var first = StatusOf(model, enabled);
        Assert.Equal("Binance", first.ExchangeName);
        Assert.True(first.Enabled);
        Assert.False(first.KeyRefused);
        Assert.False(first.KeyUnreadable);
        Assert.Equal(connectedAt, first.CatalogueAt);
        Assert.True(first.CatalogueKept);
        Assert.False(first.CatalogueFailed);
        // The invoice waits on the first account, so that is the one that was read.
        Assert.Equal(host.Now, first.LastReadAt);
        Assert.Null(first.LastError);
        Assert.Null(first.LastErrorAt);

        var second = StatusOf(model, disabled);
        Assert.False(second.Enabled);
        Assert.False(second.KeyRefused);
        Assert.Null(second.LastReadAt);
        // Nobody reads the assets and networks of an account payers are not sent to.
        Assert.False(second.CatalogueKept);

        var third = StatusOf(model, elsewhere);
        Assert.Equal("Bybit", third.ExchangeName);
        Assert.True(third.Enabled);
        Assert.Null(third.LastReadAt);
    }

    [Fact]
    public async Task A_refused_key_and_a_key_that_cannot_be_read_are_told_apart()
    {
        await using var host = await TestHost.CreateAsync(database);
        var refused = await host.AddAccountAsync(Store, label: "Refused");
        var unreadable = await host.AddAccountAsync(Store, label: "Unreadable");
        var fine = await host.AddAccountAsync(Store, label: "Fine");
        refused.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, refused.Id);
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == unreadable.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Credentials, "not a stored key"));

        var model = await OpenAsync(host, Accepting("USDT"));

        var first = StatusOf(model, refused);
        Assert.True(first.KeyRefused);
        Assert.False(first.KeyUnreadable);
        Assert.Contains("Invalid API-key.", first.LastError);
        Assert.Equal(host.Now, first.LastErrorAt);
        // A refused key is the news, not that the read it was found by failed.
        Assert.False(first.CatalogueKept);
        var second = StatusOf(model, unreadable);
        Assert.True(second.KeyUnreadable);
        Assert.False(second.KeyRefused);
        var third = StatusOf(model, fine);
        Assert.False(third.KeyRefused);
        Assert.False(third.KeyUnreadable);
        Assert.Null(third.LastError);
    }

    [Fact]
    public async Task An_account_that_is_not_read_is_not_said_to_be_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        // Bybit has no push connection, Binance has one: with an account there the page has that column.
        var refused = await host.AddAccountAsync(Store, exchange: "bybit", label: "Refused");
        var unreadable = await host.AddAccountAsync(Store, exchange: "bybit", label: "Unreadable");
        var fine = await host.AddAccountAsync(Store, exchange: "bybit", label: "Fine");
        var disabled = await host.AddAccountAsync(Store, exchange: "bybit", label: "Disabled", enabled: false);
        var pushed = await host.AddAccountAsync(Store, label: "Pushed");
        foreach (var (account, kind) in new[] { (refused, ExchangeKind.Bybit), (pushed, ExchangeKind.Binance) })
        {
            account.Exchange.NetworksError = new ExchangeApiException(kind, HttpStatusCode.Unauthorized, "401", "Invalid API-key.");
            await host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        }
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == unreadable.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Credentials, "not a stored key"));

        var page = await RenderAsync(host, Accepting("USDT"));

        string Cell(TestAccount account, int column) => page.TextOf($"#AccountStates tr[data-account-id='{account.Id}'] td:nth-child({column})");
        const string whileWaiting = "never Its deposits are read while an invoice waits on it.";
        Assert.Equal(whileWaiting, Cell(fine, 4));
        // An invoice that got the account before it was disabled still waits there, and it is read for that invoice.
        Assert.Equal(whileWaiting, Cell(disabled, 4));
        // The status of these two says that the account is not read, so no other cell says that it is.
        Assert.Equal("Key refused The account is not read until its key is saved again.", Cell(refused, 2));
        Assert.Equal("never", Cell(refused, 4));
        Assert.Equal("None for this account.", Cell(refused, 5));
        Assert.Equal("Key unreadable The stored key can't be read on this server, so the account is not read. Enter the key again.", Cell(unreadable, 2));
        Assert.Equal("never", Cell(unreadable, 4));
        Assert.Equal("None for this account.", Cell(unreadable, 5));
        Assert.Equal("None for this account; it is read on a timer.", Cell(fine, 5));
        Assert.Equal("never", Cell(pushed, 4));
        Assert.Equal("Off while the account's key can't be used.", Cell(pushed, 5));
        Assert.Equal("A push connection only makes the server read an account sooner. With or without it, the deposits of an account whose key works " +
                     "are read on a timer while an invoice waits there.", page.TextOf("#PushNote"));
    }

    [Fact]
    public async Task A_catalogue_that_could_not_be_read_is_told_with_its_age_and_without_key_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var readAt = host.Now;
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.Id));
        host.Advance(TimeSpan.FromHours(3));
        // An exchange can repeat what was sent to it.
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.ServiceUnavailable, "-1001",
            $"Internal error for key {credentials.ApiKey} signed with {credentials.ApiSecret} and {credentials.Passphrase}.");
        Assert.NotNull(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var store = Accepting("USDT");

        var model = await OpenAsync(host, store);

        var status = StatusOf(model, account);
        Assert.True(status.CatalogueFailed);
        Assert.False(status.KeyRefused);
        // What is stored is what was read three hours ago.
        Assert.Equal(readAt, status.CatalogueAt);
        Assert.Equal(host.Now, status.LastErrorAt);
        Assert.StartsWith(CatalogueReader.ErrorPrefix + "Binance: Internal error for key *** signed with *** and ***.", status.LastError);
        var everything = await EverythingAsync(host, store);
        Assert.DoesNotContain(credentials.ApiKey, everything);
        Assert.DoesNotContain(credentials.ApiSecret, everything);
        Assert.DoesNotContain(credentials.Passphrase!, everything);

        // The next read that works takes the note away again.
        account.Exchange.NetworksError = null;
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        var after = StatusOf(await OpenAsync(host, store), account);
        Assert.False(after.CatalogueFailed);
        Assert.Null(after.LastError);
        Assert.Equal(host.Now, after.CatalogueAt);
    }

    [Fact]
    public async Task Only_an_exchange_with_a_push_connection_gets_a_push_state()
    {
        await using var host = await TestHost.CreateAsync(database);
        var pushing = await host.AddAccountAsync(Store);
        var polling = await host.AddAccountAsync(Store, exchange: "bybit");

        var model = await OpenAsync(host);

        // No invoice waits on the account, so no connection is kept: that is no fault.
        var push = StatusOf(model, pushing).Push;
        Assert.NotNull(push);
        Assert.Equal(new PushStatus(PushConnection.Idle, null, 0, null), push);
        Assert.Null(StatusOf(model, polling).Push);
        Assert.True(OverviewService.HasPush(pushing.View));
        Assert.False(OverviewService.HasPush(polling.View));
        // A region this version does not know has no address to connect to.
        Assert.False(OverviewService.HasPush(pushing.View with { Region = "no-such-region" }));
    }

    [Fact]
    public async Task A_push_connection_is_shown_connected_and_then_with_its_last_problem_without_key_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.Id));

        var connected = StatusOf(await OpenAsync(host), account).Push;
        Assert.Equal(new PushStatus(PushConnection.Connected, null, 0, null), connected);

        // The client tries again and tells what went wrong. The page does not count on that text being
        // safe, as the text of an exchange's client is: this one repeats what was sent to the exchange.
        client.IsConnected = false;
        client.LastError = $"login failed for {credentials.ApiKey}\r\nsign={credentials.ApiSecret}\npassphrase={credentials.Passphrase}";

        var push = StatusOf(await OpenAsync(host), account).Push;
        Assert.NotNull(push);
        Assert.Equal(PushConnection.Connecting, push.Connection);
        Assert.Equal("login failed for *** sign=*** passphrase=***", push.Problem);
        Assert.Equal(host.PushState.LastError(account.AccountKey), push.Problem);
        var everything = await EverythingAsync(host);
        Assert.DoesNotContain(credentials.ApiKey, everything);
        Assert.DoesNotContain(credentials.ApiSecret, everything);
        Assert.DoesNotContain(credentials.Passphrase!, everything);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_push_client_that_gave_up_is_shown_as_ended_with_the_time_of_the_next_try()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var credentials = CredentialsOf(host, await host.AccountRowAsync(account.Id));
        var work = host.PushHub.ClientTask(account.AccountKey);
        Assert.NotNull(work);
        host.Push.Created.Single().Fail(new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Forbidden, "-1003",
            $"Too many connections for {credentials.ApiKey}."));
        await work.WaitAsync(Patience, TestContext.Current.CancellationToken);

        // Ended, and the hub has not looked yet: when the next client starts is not decided.
        var ended = StatusOf(await OpenAsync(host), account).Push;
        Assert.NotNull(ended);
        Assert.Equal(PushConnection.Paused, ended.Connection);
        Assert.Equal(1, ended.EndedInARow);
        Assert.Null(ended.NextStart);
        Assert.Equal("Binance: Too many connections for ***. (code -1003) [HTTP 403]", ended.Problem);

        await host.PushHub.SyncAsync();

        var paused = StatusOf(await OpenAsync(host), account).Push;
        Assert.NotNull(paused);
        Assert.Equal(PushConnection.Paused, paused.Connection);
        Assert.Equal(1, paused.EndedInARow);
        Assert.Equal(host.Now + PushHub.RestartPause, paused.NextStart);
        Assert.Equal(ended.Problem, paused.Problem);
        Assert.DoesNotContain(credentials.ApiKey, await EverythingAsync(host));

        // The next client connects: the page shows a working connection and nothing of the old problem.
        host.Advance(PushHub.RestartPause);
        await host.PushHub.SyncAsync();
        var again = StatusOf(await OpenAsync(host), account).Push;
        Assert.NotNull(again);
        Assert.Equal(PushConnection.Connected, again.Connection);
        Assert.Equal(0, again.EndedInARow);
        Assert.Null(again.NextStart);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_push_connection_that_could_not_be_set_up_and_one_that_is_off_for_a_refused_key_say_so()
    {
        // The pretend factory hands out no client, as the real one does when it can't build one.
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        Assert.Equal(new PushStatus(PushConnection.Unavailable, null, 0, null), StatusOf(await OpenAsync(host), account).Push);

        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, account.Id);
        await host.PushHub.SyncAsync();

        Assert.Equal(new PushStatus(PushConnection.Off, null, 0, null), StatusOf(await OpenAsync(host), account).Push);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task A_push_connection_that_could_not_be_set_up_says_what_stood_in_the_way()
    {
        var factory = new FailingPushFactory("The stored API key can't be read on this server. Enter the key again.");
        await using var host = await TestHost.CreateAsync(database, configure: services => services.AddSingleton<IPushClientFactory>(factory));
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        Assert.Equal(new PushStatus(PushConnection.Unavailable, factory.Problem, 0, null), StatusOf(await OpenAsync(host), account).Push);

        await host.PushHub.StopAllAsync();
    }

    /// <summary>A push client factory that cannot build a client, and says why in words that may be shown.</summary>
    private sealed class FailingPushFactory(string problem) : IPushClientFactory
    {
        public string Problem => problem;

        public IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options) =>
            throw new AccountUnavailableException(problem);
    }

    [Fact]
    public async Task Asking_for_the_state_of_a_push_connection_changes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store);

        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(account.AccountKey));
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot("binance:nobody"));
        await host.ReserveAsync(Store, "inv-1");
        // The hub has not looked yet.
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(account.AccountKey));
        await host.PushHub.SyncAsync();

        for (var i = 0; i < 3; i++)
            Assert.Equal(new PushSnapshot(PushPhase.Running, 0, null), host.PushHub.Snapshot(account.AccountKey));
        Assert.Single(host.Push.Created);
        Assert.Equal([account.AccountKey], host.PushHub.ActiveKeys);

        await host.PushHub.StopAllAsync();
        Assert.Equal(new PushSnapshot(PushPhase.NotNeeded, 0, null), host.PushHub.Snapshot(account.AccountKey));
    }

    // ---- What the accounts hold ---------------------------------------------------------------------

    [Fact]
    public async Task The_page_names_how_the_store_tells_payments_apart()
    {
        await using var host = await TestHost.CreateAsync(database);

        var standard = await OpenAsync(host);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.LockScope = LockScope.Network;
            s.MaxAmountSlots = 7;
        });
        var changed = await OpenAsync(host);

        Assert.NotNull(standard.Load);
        Assert.Equal((MatchMode.ReservedAddress, LockScope.Asset, 50), (standard.Load.Mode, standard.Load.Scope, standard.Load.MaxAmountSlots));
        Assert.NotNull(changed.Load);
        Assert.Equal((MatchMode.ExactAmount, LockScope.Network, 7), (changed.Load.Mode, changed.Load.Scope, changed.Load.MaxAmountSlots));
    }

    [Fact]
    public async Task Free_accounts_are_counted_and_nothing_is_listed_as_held()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store);
        // Not an account a payer can be sent to.
        await host.AddAccountAsync(Store, enabled: false);

        var model = await OpenAsync(host, Accepting("USDT"));

        var usdt = LoadOf(model, "USDT");
        Assert.Equal((2, 0, 0), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.False(usdt.Full);
        Assert.Empty(usdt.BusyNetworks);
        Assert.Null(usdt.HighestStep);
        Assert.Empty(usdt.Held);
    }

    [Fact]
    public async Task With_one_invoice_per_account_the_page_counts_the_accounts_that_wait_until_none_is_free()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "First");
        var second = await host.AddAccountAsync(Store, label: "Second");
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1");

        var one = LoadOf(await OpenAsync(host, store), "USDT");

        Assert.Equal((2, 1, 1), (one.Accounts, one.Waiting, one.Invoices));
        Assert.False(one.Full);
        Assert.Empty(one.BusyNetworks);
        var held = Assert.Single(one.Held);
        Assert.Equal((first.Id, "First", "Binance", false), (held.AccountId, held.Label, held.ExchangeName, held.OtherStore));
        // The claim is on the asset, whichever network the payer picked.
        Assert.Equal([new HeldClaim("inv-1", null, null)], held.Own);

        await host.ReserveAsync(Store, "inv-2", networkId: "ethereum");

        var both = LoadOf(await OpenAsync(host, store), "USDT");
        Assert.Equal((2, 2, 2), (both.Accounts, both.Waiting, both.Invoices));
        Assert.True(both.Full);
        Assert.Equal([Ethereum, Tron], both.BusyNetworks.Order().ToArray());
        Assert.Equal([first.Id, second.Id], both.Held.Select(h => h.AccountId).ToArray());
        // What the page says is what the next payer gets.
        var next = await host.Reservations.ReserveAsync(host.Request(Store, "inv-3"));
        Assert.Equal(ReserveOutcome.Busy, next.Outcome);
    }

    [Fact]
    public async Task With_a_claim_per_network_only_the_network_of_the_invoice_is_busy_where_the_exchange_allows_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store);
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1");

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");

        Assert.Equal((1, 1, 1), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.False(usdt.Full);
        Assert.Equal([Tron], usdt.BusyNetworks);
        var held = Assert.Single(usdt.Held);
        Assert.Equal(account.Id, held.AccountId);
        Assert.Equal([new HeldClaim("inv-1", Tron, null)], held.Own);
        // And so it is: the other network still takes an invoice, the same one does not.
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"))).Outcome);
        await host.ReserveAsync(Store, "inv-3", networkId: "ethereum");
        Assert.True(LoadOf(await OpenAsync(host, store), "USDT").Full);
    }

    [Fact]
    public async Task An_exchange_that_does_not_say_the_network_of_a_deposit_is_held_on_every_network()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        await host.AddAccountAsync(Store, exchange: "bybit");
        await host.ReserveAsync(Store, "inv-1");

        var usdt = LoadOf(await OpenAsync(host, Accepting("USDT")), "USDT");

        Assert.True(usdt.Full);
        Assert.Equal([new HeldClaim("inv-1", null, null)], Assert.Single(usdt.Held).Own);
        Assert.Equal(ReserveOutcome.Busy,
            (await host.Reservations.ReserveAsync(host.Request(Store, "inv-2", networkId: "ethereum"))).Outcome);
    }

    [Fact]
    public async Task With_exact_amounts_the_page_counts_invoices_and_names_the_furthest_amount_step()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 3;
        });
        var account = await host.AddAccountAsync(Store);
        var store = Accepting("USDT");

        Assert.Null(LoadOf(await OpenAsync(host, store), "USDT").HighestStep);

        await host.ReserveAsync(Store, "inv-1", amount: 10m);
        await host.ReserveAsync(Store, "inv-2", amount: 10m);
        await host.ReserveAsync(Store, "inv-3", amount: 25.5m);

        var model = await OpenAsync(host, store);
        var usdt = LoadOf(model, "USDT");
        Assert.Equal(3, model.Load!.MaxAmountSlots);
        Assert.Equal((1, 1, 3), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        // Two invoices ask for the same amount: the second was moved one step.
        Assert.Equal(2, usdt.HighestStep);
        // An account takes more invoices as long as their amounts differ.
        Assert.False(usdt.Full);
        Assert.Empty(usdt.BusyNetworks);
        var held = Assert.Single(usdt.Held);
        Assert.Equal(account.Id, held.AccountId);
        Assert.Equal(
        [
            new HeldClaim("inv-1", null, 10m),
            new HeldClaim("inv-2", null, 10.01m),
            new HeldClaim("inv-3", null, 25.5m)
        ], held.Own.OrderBy(c => c.InvoiceId, StringComparer.Ordinal).ToArray());

        // The last step for that amount, and then the answer the page announces for a step beyond it.
        await host.ReserveAsync(Store, "inv-4", amount: 10m);
        Assert.Equal(3, LoadOf(await OpenAsync(host, store), "USDT").HighestStep);
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-5", amount: 10m))).Outcome);
    }

    [Fact]
    public async Task Of_many_invoices_on_an_account_the_page_names_the_ones_that_asked_first_and_counts_them_all()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        var account = await host.AddAccountAsync(Store, label: "Busy account",
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        var store = Accepting("USDT", "USDC");
        const int invoices = OverviewService.MaxHeldListed + 3;
        for (var i = 1; i <= invoices; i++)
        {
            host.Advance(TimeSpan.FromSeconds(1));
            await host.ReserveAsync(Store, $"inv-{i:D2}", amount: 10m + i);
        }
        // Fewer for another asset, one of them by an invoice that also asked for the first.
        host.Advance(TimeSpan.FromSeconds(1));
        await host.ReserveAsync(Store, "inv-01", "USDC", amount: 7m);
        host.Advance(TimeSpan.FromSeconds(1));
        await host.ReserveAsync(Store, "inv-usdc", "USDC", amount: 8m);

        var model = await OpenAsync(host, store);

        var usdt = LoadOf(model, "USDT");
        Assert.Equal((1, 1, invoices), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        var held = Assert.Single(usdt.Held);
        Assert.Equal(account.Id, held.AccountId);
        // All of them are counted; the ones that have waited longest are named, in the order they asked.
        Assert.Equal(invoices, held.OwnCount);
        Assert.Equal(
            Enumerable.Range(1, OverviewService.MaxHeldListed).Select(i => new HeldClaim($"inv-{i:D2}", null, 10m + i)).ToArray(),
            held.Own);
        // What is said about the asset comes from all of them, named or not.
        Assert.Equal(1, usdt.HighestStep);
        var usdc = LoadOf(model, "USDC");
        Assert.Equal((1, 1, 2), (usdc.Accounts, usdc.Waiting, usdc.Invoices));
        var heldUsdc = Assert.Single(usdc.Held);
        Assert.Equal(2, heldUsdc.OwnCount);
        Assert.Equal([new HeldClaim("inv-01", null, 7m), new HeldClaim("inv-usdc", null, 8m)], heldUsdc.Own);

        var page = await RenderAsync(host, store);
        var row = page.Part($"#Held-USDT tr[data-account-id='{account.Id}']");
        Assert.Equal($"{invoices} invoice(s) of this store", row.TextOf("summary"));
        Assert.Equal(OverviewService.MaxHeldListed, row.Count("li a"));
        Assert.Equal(Enumerable.Range(1, OverviewService.MaxHeldListed).Select(i => $"inv-{i:D2}").ToArray(), row.TextsOf("li a"));
        Assert.Equal("and 3 more that asked later", row.TextOf("[data-more-invoices]"));
        Assert.Equal("3", row.Attribute("[data-more-invoices]", "data-more-invoices"));
        Assert.NotNull(row.Attribute("details", "open"));
        var rowUsdc = page.Part($"#Held-USDC tr[data-account-id='{account.Id}']");
        Assert.Equal("2 invoice(s) of this store", rowUsdc.TextOf("summary"));
        Assert.False(rowUsdc.Has("[data-more-invoices]"));
        Assert.Empty(page.DeadEnds);

        // One invoice ends: the next one moves up, and the number follows.
        await host.Reservations.ReleaseAsync((await host.AllReservationsAsync()).Single(r => r.InvoiceId == "inv-02" && r.Asset == "USDT").Id);
        var after = Assert.Single(LoadOf(await OpenAsync(host, store), "USDT").Held);
        Assert.Equal(invoices - 1, after.OwnCount);
        Assert.Equal(["inv-01", "inv-03", "inv-04", "inv-05", "inv-06"], after.Own.Select(c => c.InvoiceId).ToArray());
    }

    [Fact]
    public async Task The_invoices_of_each_account_are_counted_and_named_apart_and_another_store_s_are_neither()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        await host.SaveSettingsAsync(Other, s => s.Mode = MatchMode.ExactAmount);
        var first = await host.AddAccountAsync(Store, uid: "shared-overview-many", label: "First");
        await host.AddAccountAsync(Other, uid: "shared-overview-many", label: "Theirs");
        var store = Accepting("USDT");
        // The other store fills the shared exchange account with more invoices than the page would name.
        for (var i = 1; i <= OverviewService.MaxHeldListed + 4; i++)
            await host.ReserveAsync(Other, $"theirs-{i:D2}", amount: 100m + i);
        for (var i = 1; i <= 14; i++)
        {
            // From the eighth invoice on the store sends payers to a second account first.
            if (i == 8)
                await host.Accounts.ReorderAsync(Store, [(await host.AddAccountAsync(Store, label: "Second")).Id, first.Id]);
            host.Advance(TimeSpan.FromSeconds(1));
            await host.ReserveAsync(Store, $"inv-{i:D2}", amount: 10m + i);
        }
        var second = (await host.Accounts.ListAsync(Store)).Single(a => a.Label == "Second");

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");

        Assert.Equal(14, usdt.Invoices);
        Assert.Equal([second.Id, first.Id], usdt.Held.Select(h => h.AccountId).ToArray());
        Assert.Equal([7, 7], usdt.Held.Select(h => h.OwnCount).ToArray());
        Assert.Equal(["inv-08", "inv-09", "inv-10", "inv-11", "inv-12"], usdt.Held[0].Own.Select(c => c.InvoiceId).ToArray());
        Assert.Equal(["inv-01", "inv-02", "inv-03", "inv-04", "inv-05"], usdt.Held[1].Own.Select(c => c.InvoiceId).ToArray());
        Assert.Equal([false, true], usdt.Held.Select(h => h.OtherStore).ToArray());
        var page = await RenderAsync(host, store);
        Assert.DoesNotContain("theirs-", page.Text);
        Assert.Equal("In use by another store", page.TextOf($"#Held-USDT tr[data-account-id='{first.Id}'] [data-other-store]"));
    }

    [Fact]
    public async Task A_claim_another_store_holds_on_a_shared_exchange_account_counts_and_tells_nothing_about_that_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var mine = await host.AddAccountAsync(Store, uid: "shared-overview-1", label: "Shared account");
        var theirs = await host.AddAccountAsync(Other, uid: "shared-overview-1", label: "Label of the other store");
        Assert.Equal(mine.AccountKey, theirs.AccountKey);
        var reservation = await host.ReserveAsync(Other, "inv-of-the-other-store");
        var store = Accepting("USDT");

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");

        // The exchange account is the same one, so it is busy for this store too.
        Assert.Equal((1, 1, 0), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.True(usdt.Full);
        var held = Assert.Single(usdt.Held);
        Assert.Equal((mine.Id, "Shared account"), (held.AccountId, held.Label));
        Assert.Empty(held.Own);
        Assert.True(held.OtherStore);
        Assert.Equal(ReserveOutcome.Busy, (await host.Reservations.ReserveAsync(host.Request(Store, "inv-1"))).Outcome);

        var everything = await EverythingAsync(host, store);
        Assert.DoesNotContain("inv-of-the-other-store", everything);
        Assert.DoesNotContain(Other, everything);
        Assert.DoesNotContain("Label of the other store", everything);
        Assert.DoesNotContain(theirs.Id, everything);
        Assert.DoesNotContain(reservation.Id, everything);
        Assert.DoesNotContain(reservation.Address!, everything);

        // The other store's page shows its own invoice, and nothing says another store is involved.
        var other = LoadOf(await OpenAsync(host, AcceptingIn(Other, "USDT"), Other), "USDT");
        var theirHeld = Assert.Single(other.Held);
        Assert.Equal([new HeldClaim("inv-of-the-other-store", null, null)], theirHeld.Own);
        Assert.False(theirHeld.OtherStore);
    }

    [Fact]
    public async Task What_an_invoice_still_holds_is_listed_when_the_asset_is_no_longer_accepted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var store = Accepting("USDT");
        Assert.True(StoreAssets.SetAccepted(store, "USDT", false));

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");

        // No new invoice gets an account for it, and the old one still waits.
        Assert.Equal((0, 0, 1), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.False(usdt.Full);
        var held = Assert.Single(usdt.Held);
        Assert.Equal(account.Id, held.AccountId);
        Assert.Equal([new HeldClaim("inv-1", null, null)], held.Own);
    }

    [Fact]
    public async Task A_claim_that_was_released_is_no_longer_held()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        var store = Accepting("USDT");
        Assert.True(LoadOf(await OpenAsync(host, store), "USDT").Full);

        Assert.True(await host.Reservations.ReleaseAsync(reservation.Id));

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        Assert.Equal((1, 0, 0), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.False(usdt.Full);
        Assert.Empty(usdt.Held);
    }

    // What the page says above the list of held accounts, and the list itself, are two readings of the same
    // claims. An account that holds an invoice and gets no new one is in the list and not among the accounts
    // the sentence counts, so the page has to say that it is there and why.

    private static string LoadSentences(RenderedView page, string asset) => page.TextOf($"[data-load-asset='{asset}'] > p");

    private static string[] HeldRows(RenderedView page, string asset) =>
        page.Parts($"#Held-{asset} tbody tr").Select(row => row.Attribute("data-new-invoices") ?? "").ToArray();

    private const string OneOther =
        "1 other account(s) are listed below: they are still held by invoices that got them earlier, and no new invoice is sent to them.";

    [Fact]
    public async Task While_every_held_account_takes_new_invoices_the_sentence_counts_what_the_list_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, label: "First");
        await host.AddAccountAsync(Store, label: "Second");
        await host.ReserveAsync(Store, "inv-1");

        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.Equal("1 of 2 account(s) are held for a USDT invoice. The next USDT invoice gets a free account.", LoadSentences(page, "USDT"));
        Assert.Equal(["true"], HeldRows(page, "USDT"));
        Assert.False(page.Has("[data-other-held], [data-no-new-invoices]"));
    }

    [Fact]
    public async Task A_disabled_account_that_still_holds_an_invoice_is_listed_as_one_that_gets_no_new_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "First");
        await host.AddAccountAsync(Store, label: "Second");
        var store = Accepting("USDT");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(first.AccountKey, reservation.AccountKey);
        Assert.True((await host.Accounts.UpdateAsync(Store, first.Id, new AccountUpdate { Enabled = false })).Ok);

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        var page = await RenderAsync(host, store);

        // One account a payer can be sent to, and it holds nothing: the one that holds the invoice is not among them.
        Assert.Equal((1, 0, 1), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        var held = Assert.Single(usdt.Held);
        Assert.Equal((first.Id, HeldAccountLimit.Disabled), (held.AccountId, held.Limit));
        Assert.Equal("None of the 1 account(s) that take USDT is held for an invoice: all are free. " + OneOther, LoadSentences(page, "USDT"));
        Assert.Equal("#Held-USDT", page.Attribute("[data-load-asset='USDT'] [data-other-held] a", "href"));
        Assert.Equal(["false"], HeldRows(page, "USDT"));
        Assert.Equal("Disabled: no new invoice is sent to it", page.TextOf($"#Held-USDT tr[data-account-id='{first.Id}'] [data-no-new-invoices]"));
        // And so it is: the next invoice goes to the other account.
        Assert.NotEqual(first.AccountKey, (await host.ReserveAsync(Store, "inv-2")).AccountKey);
    }

    [Fact]
    public async Task An_account_whose_key_was_refused_while_it_holds_an_invoice_is_listed_that_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "First");
        var second = await host.AddAccountAsync(Store, label: "Second");
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(Store, "inv-2");
        first.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await host.Accounts.RefreshCatalogueAsync(Store, first.Id);

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        var page = await RenderAsync(host, store);

        Assert.Equal((1, 1, 2), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.Equal([(first.Id, HeldAccountLimit.KeyRefused), (second.Id, HeldAccountLimit.None)],
            usdt.Held.Select(h => (h.AccountId!, h.Limit)).ToArray());
        // The list has two rows, and the two sentences together count two accounts.
        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. " + OneOther + " " + NoneFreeTold, LoadSentences(page, "USDT"));
        Assert.Equal(["false", "true"], HeldRows(page, "USDT"));
        Assert.Equal("Its key does not work: no new invoice is sent to it",
            page.TextOf($"#Held-USDT tr[data-account-id='{first.Id}'] [data-no-new-invoices]"));
        Assert.False(page.Has($"#Held-USDT tr[data-account-id='{second.Id}'] [data-no-new-invoices]"));
    }

    [Fact]
    public async Task An_account_that_stopped_taking_the_asset_while_it_holds_an_invoice_is_listed_that_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "First");
        await host.AddAccountAsync(Store, label: "Second");
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1");
        first.Exchange.ClearNetworks().Offer("USDC", "tron", "TRX");
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, first.Id));

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        var page = await RenderAsync(host, store);

        Assert.Equal((1, 0, 1), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.Equal(HeldAccountLimit.AssetNotTaken, Assert.Single(usdt.Held).Limit);
        Assert.Equal("None of the 1 account(s) that take USDT is held for an invoice: all are free. " + OneOther, LoadSentences(page, "USDT"));
        Assert.Equal("No new USDT invoice is sent to it: it takes USDT on no network this store accepts",
            page.TextOf($"#Held-USDT tr[data-account-id='{first.Id}'] [data-no-new-invoices]"));
    }

    [Fact]
    public async Task What_an_invoice_holds_on_an_account_the_store_no_longer_has_is_listed_without_a_way_to_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "First");
        await host.AddAccountAsync(Store, label: "Second");
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1");
        // The account service does not remove an account an invoice waits on; a row that went another way is still a claim.
        await using (var db = database.CreateContext())
            Assert.Equal(1, await db.Accounts.Where(a => a.Id == first.Id).ExecuteDeleteAsync(TestContext.Current.CancellationToken));

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        var page = await RenderAsync(host, store);

        Assert.Equal((1, 0, 1), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        var held = Assert.Single(usdt.Held);
        Assert.Equal((null, HeldAccountLimit.Removed), (held.AccountId, held.Limit));
        Assert.Equal("None of the 1 account(s) that take USDT is held for an invoice: all are free. " + OneOther, LoadSentences(page, "USDT"));
        Assert.Equal(["false"], HeldRows(page, "USDT"));
        Assert.Equal("An account at Binance this store no longer has", page.TextOf("#Held-USDT tbody tr td:nth-child(1)"));
        Assert.Empty(page.DeadEnds);
    }

    [Fact]
    public async Task With_exact_amounts_the_invoices_on_an_account_that_gets_no_new_one_are_counted_and_the_account_is_marked()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        var first = await host.AddAccountAsync(Store, label: "First");
        var store = Accepting("USDT");
        await host.ReserveAsync(Store, "inv-1", amount: 10m);
        await host.ReserveAsync(Store, "inv-2", amount: 20m);
        Assert.True((await host.Accounts.UpdateAsync(Store, first.Id, new AccountUpdate { Enabled = false })).Ok);
        var second = await host.AddAccountAsync(Store, label: "Second");
        await host.ReserveAsync(Store, "inv-3", amount: 30m);

        var usdt = LoadOf(await OpenAsync(host, store), "USDT");
        var page = await RenderAsync(host, store);

        Assert.Equal((1, 1, 3), (usdt.Accounts, usdt.Waiting, usdt.Invoices));
        Assert.Equal([(first.Id, HeldAccountLimit.Disabled, 2), (second.Id, HeldAccountLimit.None, 1)],
            usdt.Held.Select(h => (h.AccountId!, h.Limit, h.Own.Count)).ToArray());
        Assert.StartsWith("3 invoice(s) of this store hold an account for USDT and 1 of 1 account(s) that take USDT are in use. " + OneOther,
            LoadSentences(page, "USDT"));
        Assert.Equal(["false", "true"], HeldRows(page, "USDT"));

        // With none left that takes new invoices, the page says that, and still marks the rows.
        Assert.True((await host.Accounts.UpdateAsync(Store, second.Id, new AccountUpdate { Enabled = false })).Ok);
        var none = await RenderAsync(host, store);

        Assert.StartsWith("No account can be given to a new USDT invoice right now. What is listed here is still held by invoices that got their account earlier.",
            LoadSentences(none, "USDT"));
        Assert.False(none.Has("[data-other-held]"));
        Assert.Equal(["false", "false"], HeldRows(none, "USDT"));
    }

    // What a payer learns when no account is free depends on how many networks the asset can be paid on. With
    // several the payer chooses one, and the plugin's answer to that choice is shown. With one BTCPay Server
    // asks for the address while it opens the asset and writes the plugin's answer to the invoice's log: the
    // payer reads nothing and has no address. The page says the one or the other, and these tests take both
    // from BTCPay Server's own invoice code.

    private const string FreeAgain = "An account is free again a set time after the invoice that holds it is paid or ends; the settings say how long.";

    private const string NoneFreeTold =
        "No account is free for one more invoice: its payer is told that all accounts are busy when picking USDT. " + FreeAgain;

    private const string NoneFreeNoAddress =
        "No account is free for one more invoice: its payer gets no address to pay to when picking USDT. " + FreeAgain;

    private const string BusyAnswer = "All accounts are busy for USDT right now. Please try again in a moment or pick another asset.";

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    [Fact]
    public async Task With_several_networks_the_payer_reads_that_all_accounts_are_busy_and_the_page_says_that()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id);

        var first = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(first.Id)).Ok);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(first.Id, "tron")).Status);

        // The next invoice opens the asset, its payer chooses, and the answer to the choice is the plugin's.
        var second = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(second.Id)).Ok);
        var answer = await checkout.PickAsync(second.Id, "ethereum");
        Assert.Equal((SelectNetworkStatus.Unavailable, BusyAnswer), (answer.Status, answer.Message));
        Assert.True(string.IsNullOrEmpty((await checkout.PromptAsync(second.Id)).Destination));

        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. " + NoneFreeTold, LoadSentences(page, "USDT"));
        // The invoice that holds the account keeps its address, which is why the sentence is about one more.
        Assert.Equal(SelectNetworkStatus.Unchanged, (await checkout.PickAsync(first.Id, "tron")).Status);
    }

    [Fact]
    public async Task With_one_network_the_payer_gets_no_address_and_no_word_and_the_page_does_not_say_the_payer_is_told()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX"));

        // Nothing to choose: the first invoice has the only account as soon as its payer opens the asset.
        var first = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(first.Id)).Ok);
        Assert.False(string.IsNullOrEmpty((await checkout.PromptAsync(first.Id)).Destination));

        // For the next one BTCPay Server asks for the address itself. The plugin's answer goes to the
        // invoice's log, the asset is not opened, and the payer has neither an address nor a word about it.
        var second = await checkout.CreateInvoiceAsync(store);
        var opening = await checkout.OpenAsync(second.Id);
        Assert.False(opening.Ok);
        Assert.Contains("Payment method unavailable (" + BusyAnswer + ")", opening.Log);
        var prompt = await checkout.PromptAsync(second.Id);
        Assert.False(prompt.Activated);
        Assert.True(string.IsNullOrEmpty(prompt.Destination));

        var load = LoadOf(await OpenAsync(checkout.Host, store, store.Id), "USDT");
        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.True(load.Full);
        Assert.False(load.SeveralNetworks);
        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. " + NoneFreeNoAddress, LoadSentences(page, "USDT"));
        Assert.DoesNotContain("is told", page.Text);
    }

    [Fact]
    public async Task Where_only_some_networks_have_no_free_account_the_payer_who_picks_one_of_them_reads_it()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.SaveSettingsAsync(store.Id, s => s.LockScope = LockScope.Network);
        await checkout.Host.AddAccountAsync(store.Id);

        var first = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(first.Id)).Ok);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(first.Id, "tron")).Status);

        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. No account is free for one more invoice on: " + Tron +
                     ". Its payer is told that all accounts are busy when picking USDT there.",
            LoadSentences(page, "USDT"));
        Assert.False(page.Has("[data-full]"));
        // And so it is, on the network the page names and on the other one.
        var second = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(second.Id)).Ok);
        var answer = await checkout.PickAsync(second.Id, "tron");
        Assert.Equal((SelectNetworkStatus.Unavailable, BusyAnswer), (answer.Status, answer.Message));
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(second.Id, "ethereum")).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Beyond_the_last_amount_step_the_page_says_what_the_payer_of_that_many_networks_gets(bool several)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.SaveSettingsAsync(store.Id, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 2;
        });
        if (several)
            await checkout.Host.AddAccountAsync(store.Id);
        else
            await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX"));

        // Two invoices for the same amount use both steps of the only account.
        foreach (var _ in new[] { 1, 2 })
        {
            var invoice = await checkout.CreateInvoiceAsync(store);
            Assert.True((await checkout.OpenAsync(invoice.Id)).Ok);
            if (several)
                Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(invoice.Id, "tron")).Status);
            Assert.False(string.IsNullOrEmpty((await checkout.PromptAsync(invoice.Id)).Destination));
        }

        var page = await RenderAsync(checkout.Host, store, store.Id);

        const string steps = "Invoices that ask for the same amount at the same time are told apart by a slightly higher amount, one step each. " +
                             "The furthest an invoice that waits now was moved is step 2 of 2. ";
        Assert.Equal(steps + (several
                ? "A payer whose invoice would need a step beyond 2 is told that all accounts are busy."
                : "A payer whose invoice would need a step beyond 2 gets no address to pay to."),
            page.TextOf("[data-load-asset='USDT'] [data-step]"));
        Assert.False(page.Has("[data-full], [data-busy-networks]"));

        // The third invoice for that amount is the one the sentence is about.
        var third = await checkout.CreateInvoiceAsync(store);
        var opening = await checkout.OpenAsync(third.Id);
        if (several)
        {
            Assert.True(opening.Ok);
            var answer = await checkout.PickAsync(third.Id, "tron");
            Assert.Equal((SelectNetworkStatus.Unavailable, BusyAnswer), (answer.Status, answer.Message));
        }
        else
        {
            Assert.False(opening.Ok);
            Assert.Contains("Payment method unavailable (" + BusyAnswer + ")", opening.Log);
        }
        Assert.True(string.IsNullOrEmpty((await checkout.PromptAsync(third.Id)).Destination));
    }

    // ---- A rule an exchange or an account has of its own --------------------------------------------

    private const string OwnRulesText =
        "This is the store's rule. An exchange or an account has one of its own, which holds for it instead.";

    private static async Task OwnAsync(TestHost host, string store, SettingLayer layer, string id, string key, string value) =>
        Assert.Empty(await host.Settings.ChangeOverridesAsync(store, own => own.Set(layer, id, key, value)));

    [Fact]
    public async Task Without_a_rule_of_its_own_anywhere_the_page_says_the_store_s_rule_and_nothing_about_others()
    {
        await using var host = await TestHost.CreateAsync(database);
        var till = await host.AddAccountAsync(Store);

        var bare = await RenderAsync(host, Accepting("USDT"));
        // Values of their own that are no rule for what an invoice holds, and one that says what the store says.
        await OwnAsync(host, Store, SettingLayer.Exchange, "binance", SettingCatalog.PollSeconds, "20");
        await OwnAsync(host, Store, SettingLayer.Account, till.Id, SettingCatalog.ReleaseGraceMinutes, "45");
        await OwnAsync(host, Store, SettingLayer.Account, till.Id, SettingCatalog.LockScope, "Asset");
        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.False(bare.Has("#OwnRulesLine, #OwnRulesLink"));
        Assert.False(model.Load!.OwnRules);
        Assert.False(page.Has("#OwnRulesLine, #OwnRulesLink"));
        Assert.Equal(bare.TextOf("#ModeLine"), page.TextOf("#ModeLine"));
    }

    /// <summary>
    /// The store has a receiving account at Binance ("till") and at OKX ("spare"), a disabled one ("off") and
    /// a main account ("treasury") at Binance. Binance names the network of every deposit, OKX does not.
    /// </summary>
    [Theory]
    // The rule for what an invoice holds, where it does something else than the store's.
    [InlineData("till", "LockScope", "Network", false, false, true)]
    [InlineData("binance", "LockScope", "Network", false, false, true)]
    [InlineData("till", "LockScope", "Asset", false, true, true)]
    [InlineData("binance", "LockScope", "Asset", false, true, true)]
    // Where the exchange does not name the network, both rules hold the whole asset.
    [InlineData("spare", "LockScope", "Network", false, false, false)]
    [InlineData("okx", "LockScope", "Network", false, false, false)]
    [InlineData("spare", "LockScope", "Asset", false, true, false)]
    // No account receives under the rule.
    [InlineData("bitget", "LockScope", "Network", false, false, false)]
    [InlineData("off", "LockScope", "Network", false, false, false)]
    [InlineData("treasury", "LockScope", "Network", false, false, false)]
    // The number of amount steps counts where invoices are told apart by the amount, and only there.
    [InlineData("till", "MaxAmountSlots", "7", true, false, true)]
    [InlineData("okx", "MaxAmountSlots", "7", true, false, true)]
    [InlineData("till", "MaxAmountSlots", "7", false, false, false)]
    [InlineData("till", "MaxAmountSlots", "50", true, false, false)]
    [InlineData("bitget", "MaxAmountSlots", "7", true, false, false)]
    [InlineData("treasury", "MaxAmountSlots", "7", true, false, false)]
    public async Task The_page_says_that_a_rule_of_its_own_holds_somewhere_only_when_it_does_something_else_for_an_account_that_receives(
        string who, string key, string value, bool exactAmounts, bool storePerNetwork, bool said)
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = new Dictionary<string, TestAccount>
        {
            ["till"] = await host.AddAccountAsync(Store, "binance", "rule-1"),
            ["spare"] = await host.AddAccountAsync(Store, "okx", "rule-2"),
            ["off"] = await host.AddAccountAsync(Store, "binance", "rule-3", enabled: false),
            ["treasury"] = await host.AddAccountAsync(Store, "binance", "rule-4", role: Data.AccountRole.Main)
        };
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = exactAmounts ? MatchMode.ExactAmount : MatchMode.ReservedAddress;
            s.LockScope = storePerNetwork ? LockScope.Network : LockScope.Asset;
        });
        if (accounts.TryGetValue(who, out var account))
            await OwnAsync(host, Store, SettingLayer.Account, account.Id, key, value);
        else
            await OwnAsync(host, Store, SettingLayer.Exchange, who, key, value);

        var model = await OpenAsync(host, Accepting("USDT"));
        var page = await RenderAsync(host, Accepting("USDT"));

        Assert.Equal(said, model.Load!.OwnRules);
        // What the page says of the store is the store's, whoever has a rule of its own.
        Assert.Equal((storePerNetwork ? LockScope.Network : LockScope.Asset, 50), (model.Load.Scope, model.Load.MaxAmountSlots));
        Assert.Equal(storePerNetwork ? "Network" : "Asset", page.Attribute("#ModeLine", "data-scope"));
        if (said)
        {
            Assert.Equal(OwnRulesText, page.TextOf("#ModeLine #OwnRulesLine"));
            Assert.Equal("Settings per exchange and account", page.TextOf("#ModeLine #OwnRulesLink"));
            Assert.Equal($"/plugins/{Store}/exchangepay/settings/own", page.Attribute("#OwnRulesLink", "href"));
        }
        else
            Assert.False(page.Has("#OwnRulesLine, #OwnRulesLink"));
        Assert.Empty(page.DeadEnds);
    }

    [Fact]
    public async Task Another_store_s_rules_of_their_own_say_nothing_on_this_store_s_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store, "binance", "rule-own");
        var theirs = await host.AddAccountAsync(Other, "binance", "rule-theirs");
        await OwnAsync(host, Other, SettingLayer.Exchange, "binance", SettingCatalog.LockScope, "Network");
        await OwnAsync(host, Other, SettingLayer.Account, theirs.Id, SettingCatalog.LockScope, "Network");

        Assert.False((await OpenAsync(host, Accepting("USDT"))).Load!.OwnRules);
        Assert.True((await OpenAsync(host, AcceptingIn(Other, "USDT"), Other)).Load!.OwnRules);
    }

    [Theory]
    [InlineData(SettingLayer.Exchange)]
    [InlineData(SettingLayer.Account)]
    public async Task An_account_whose_own_rule_holds_one_network_stays_free_on_the_others_and_the_page_counts_it_so(SettingLayer layer)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var till = await checkout.Host.AddAccountAsync(store.Id);
        // The store's rule holds the whole asset; the one that holds for the account holds one network.
        await OwnAsync(checkout.Host, store.Id, layer, layer == SettingLayer.Exchange ? "binance" : till.Id, SettingCatalog.LockScope, "Network");

        var first = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(first.Id)).Ok);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(first.Id, "tron")).Status);

        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal("Asset", page.Attribute("#ModeLine", "data-scope"));
        Assert.Equal(OwnRulesText, page.TextOf("#OwnRulesLine"));
        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. No account is free for one more invoice on: " + Tron +
                     ". Its payer is told that all accounts are busy when picking USDT there.",
            LoadSentences(page, "USDT"));
        Assert.False(page.Has("[data-full]"));
        // And so it is, on the network the page names and on the other one.
        var second = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(second.Id)).Ok);
        var answer = await checkout.PickAsync(second.Id, "tron");
        Assert.Equal((SelectNetworkStatus.Unavailable, BusyAnswer), (answer.Status, answer.Message));
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(second.Id, "ethereum")).Status);
    }

    [Theory]
    [InlineData(SettingLayer.Exchange)]
    [InlineData(SettingLayer.Account)]
    public async Task An_account_whose_own_rule_holds_the_whole_asset_is_busy_on_every_network_though_the_store_s_rule_holds_one(SettingLayer layer)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.SaveSettingsAsync(store.Id, s => s.LockScope = LockScope.Network);
        var till = await checkout.Host.AddAccountAsync(store.Id);
        await OwnAsync(checkout.Host, store.Id, layer, layer == SettingLayer.Exchange ? "binance" : till.Id, SettingCatalog.LockScope, "Asset");

        var first = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(first.Id)).Ok);
        Assert.Equal(SelectNetworkStatus.Selected, (await checkout.PickAsync(first.Id, "tron")).Status);

        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal("Network", page.Attribute("#ModeLine", "data-scope"));
        Assert.Equal(OwnRulesText, page.TextOf("#OwnRulesLine"));
        Assert.Equal("1 of 1 account(s) are held for a USDT invoice. " + NoneFreeTold, LoadSentences(page, "USDT"));
        // The payer of the next invoice gets the account on neither network.
        var second = await checkout.CreateInvoiceAsync(store);
        Assert.True((await checkout.OpenAsync(second.Id)).Ok);
        foreach (var network in new[] { "ethereum", "tron" })
        {
            var answer = await checkout.PickAsync(second.Id, network);
            Assert.Equal((SelectNetworkStatus.Unavailable, BusyAnswer), (answer.Status, answer.Message));
        }
    }

    [Theory]
    [InlineData(SettingLayer.Exchange)]
    [InlineData(SettingLayer.Account)]
    public async Task The_last_amount_step_the_page_names_is_the_one_of_the_account_that_takes_the_asset(SettingLayer layer)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.SaveSettingsAsync(store.Id, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 2;
        });
        var till = await checkout.Host.AddAccountAsync(store.Id, configure: e => e.Offer("USDT", "tron", "TRX"));
        // One step more than the store gives.
        await OwnAsync(checkout.Host, store.Id, layer, layer == SettingLayer.Exchange ? "binance" : till.Id, SettingCatalog.MaxAmountSlots, "3");

        async Task<bool> NextAsync()
        {
            var invoice = await checkout.CreateInvoiceAsync(store);
            var opening = await checkout.OpenAsync(invoice.Id);
            var destination = (await checkout.PromptAsync(invoice.Id)).Destination;
            Assert.Equal(opening.Ok, !string.IsNullOrEmpty(destination));
            if (!opening.Ok)
                Assert.Contains("Payment method unavailable (" + BusyAnswer + ")", opening.Log);
            return opening.Ok;
        }

        const string steps = "Invoices that ask for the same amount at the same time are told apart by a slightly higher amount, one step each. " +
                             "The furthest an invoice that waits now was moved is step {0} of 3. " +
                             "A payer whose invoice would need a step beyond 3 gets no address to pay to.";
        Assert.True(await NextAsync());
        Assert.True(await NextAsync());
        var model = await OpenAsync(checkout.Host, store, store.Id);
        var page = await RenderAsync(checkout.Host, store, store.Id);

        Assert.Equal((2, 3, true), (model.Load!.MaxAmountSlots, LoadOf(model, "USDT").MaxAmountSlots, model.Load.OwnRules));
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, steps, 2), page.TextOf("[data-load-asset='USDT'] [data-step]"));
        Assert.Equal(OwnRulesText, page.TextOf("#OwnRulesLine"));
        Assert.False(page.Has("[data-full], [data-busy-networks]"));

        // The step the store would not give is given, and the one after it is the one the sentence is about.
        Assert.True(await NextAsync());
        page = await RenderAsync(checkout.Host, store, store.Id);
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, steps, 3), page.TextOf("[data-load-asset='USDT'] [data-step]"));
        Assert.False(await NextAsync());
    }

    [Fact]
    public async Task Each_asset_counts_to_the_most_steps_an_account_that_takes_it_allows()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 5;
        });
        var wide = await host.AddAccountAsync(Store, "binance", "steps-1");
        await host.AddAccountAsync(Store, "okx", "steps-2", configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "ethereum", "ETH"));
        // An account that does not receive counts for nothing, whatever it has of its own.
        var off = await host.AddAccountAsync(Store, "kraken", "steps-3", enabled: false,
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "ethereum", "ETH").Offer("DAI", "ethereum", "ETH"));
        await OwnAsync(host, Store, SettingLayer.Account, wide.Id, SettingCatalog.MaxAmountSlots, "9");
        await OwnAsync(host, Store, SettingLayer.Exchange, "okx", SettingCatalog.MaxAmountSlots, "3");
        await OwnAsync(host, Store, SettingLayer.Account, off.Id, SettingCatalog.MaxAmountSlots, "40");

        var model = await OpenAsync(host, Accepting("USDT", "USDC", "DAI"));

        Assert.Equal((5, true), (model.Load!.MaxAmountSlots, model.Load.OwnRules));
        // Both accounts take USDT: the higher number. Only the OKX account takes USDC: its number, which is
        // lower than the store's. No account that receives takes DAI: the store's.
        Assert.Equal((9, 3, 5), (LoadOf(model, "USDT").MaxAmountSlots, LoadOf(model, "USDC").MaxAmountSlots, LoadOf(model, "DAI").MaxAmountSlots));
    }

    // ---- When a part can't be read ------------------------------------------------------------------

    [Fact]
    public async Task Without_the_database_the_page_is_still_the_page_and_says_what_it_could_not_read()
    {
        FlakyDatabase? flaky = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            flaky = new FlakyDatabase(database.Factory);
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky);
        });
        await host.AddAccountAsync(Store);
        var store = Accepting("USDT");
        flaky!.FailNext = 1000;

        var model = await OpenAsync(host, store);

        Assert.Equal(Store, model.StoreId);
        Assert.Null(model.Setup);
        Assert.Null(model.Deposits);
        Assert.Null(model.Accounts);
        Assert.Null(model.Load);
        // The rates need no database.
        Assert.NotNull(model.Rates);
        Assert.Equal(["USDT"], model.Rates.Assets);
        var notes = host.Logs.Of<UIExchangePayOverviewController>();
        Assert.All(notes, n => Assert.Equal(LogLevel.Warning, n.Level));
        Assert.Equal(
        [
            $"Store {Store}: the overview could not read the accounts (InvalidOperationException)",
            $"Store {Store}: the overview could not read the settings (InvalidOperationException)"
        ], notes.Select(n => n.Message).ToArray());
        // Nobody has checked what such an error says, so its text is not passed on.
        Assert.DoesNotContain(notes, n => n.Everything.Contains("not reachable"));

        // And when the database is back, so is the page.
        flaky.FailNext = 0;
        var back = await OpenAsync(host, store);
        Assert.NotNull(back.Setup);
        Assert.NotNull(back.Deposits);
        Assert.NotNull(back.Accounts);
        Assert.NotNull(back.Load?.Assets);
    }

    [Fact]
    public async Task A_part_that_cannot_be_read_takes_no_other_part_with_it()
    {
        FlakyDatabase? flaky = null;
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            flaky = new FlakyDatabase(database.Factory);
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(flaky);
        });
        var account = await host.AddAccountAsync(Store);
        await StrayAsync(host, account);
        var store = Accepting("USDT");
        // Once read, the settings are at hand without the database.
        await OpenAsync(host, store);

        // The accounts are read, then what they hold: that second read fails.
        flaky!.LetThrough = 1;
        flaky.FailNext = 1;
        var withoutClaims = await OpenAsync(host, store);

        Assert.NotNull(withoutClaims.Setup);
        Assert.NotNull(withoutClaims.Accounts);
        Assert.NotNull(withoutClaims.Deposits);
        Assert.Equal(1, withoutClaims.Deposits.Waiting);
        // How the store tells payments apart is known; what is held is not.
        Assert.NotNull(withoutClaims.Load);
        Assert.Equal(MatchMode.ReservedAddress, withoutClaims.Load.Mode);
        Assert.Null(withoutClaims.Load.Assets);
        Assert.Equal($"Store {Store}: the overview could not read the claims (InvalidOperationException)",
            Assert.Single(host.Logs.Of<UIExchangePayOverviewController>()).Message);

        // The accounts and what they hold are read, the deposits are not.
        flaky.LetThrough = 2;
        flaky.FailNext = 1;
        var withoutDeposits = await OpenAsync(host, store);

        Assert.Null(withoutDeposits.Deposits);
        Assert.NotNull(withoutDeposits.Setup);
        Assert.NotNull(withoutDeposits.Accounts);
        Assert.NotNull(withoutDeposits.Load?.Assets);
        Assert.Equal($"Store {Store}: the overview could not read the deposits (InvalidOperationException)",
            host.Logs.Of<UIExchangePayOverviewController>().Last().Message);
    }

    [Fact]
    public async Task A_visitor_who_leaves_ends_the_request_instead_of_getting_half_a_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var controller = Controller(host, Store, Accepting("USDT"));
        using var gone = new CancellationTokenSource();
        controller.HttpContext.RequestAborted = gone.Token;
        await gone.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Overview());

        Assert.Empty(host.Logs.Of<UIExchangePayOverviewController>());
    }

    // ---- Nothing secret -----------------------------------------------------------------------------

    [Fact]
    public async Task Nothing_of_a_key_a_webhook_or_an_exchange_account_id_reaches_the_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store, uid: "uid-overview-0123456789", label: "Main account");
        var second = await host.AddAccountAsync(Store, exchange: "bybit", label: "Second account");
        // An account of the one exchange that calls the server, with its address made anew and the secret
        // its calls are signed with.
        var called = await host.AddAccountAsync(Store, exchange: "whitebit", label: "Called account");
        const string webhookSecret = "whsec-overview-0123456789abcdef";
        Assert.True((await host.Accounts.UpdateAsync(Store, called.Id, new AccountUpdate { WebhookSecret = webhookSecret })).Ok);
        var token = await host.Accounts.RegenerateWebhookTokenAsync(Store, called.Id);
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal(token, await host.Accounts.GetWebhookTokenAsync(Store, called.Id));
        var calledRow = await host.AccountRowAsync(called.Id);
        Assert.False(string.IsNullOrEmpty(calledRow.WebhookToken));
        Assert.False(string.IsNullOrEmpty(calledRow.WebhookSecret));
        var row = await host.AccountRowAsync(account.Id);
        var credentials = CredentialsOf(host, row);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await CreditedAsync(host, second, "inv-2", "dep-2", DepositState.Pending);
        await host.PushHub.SyncAsync();
        var client = host.Push.Created.First();
        client.IsConnected = false;
        client.LastError = $"wss://stream.example/ws?key={credentials.ApiKey}&secret={credentials.ApiSecret}&passphrase={credentials.Passphrase}";
        var store = Accepting("USDT");

        var opened = await EverythingAsync(host, store);
        var asked = await EverythingAsync(host, store, checkRates: true);
        // What the view is handed, and what it makes of it: the markup as it goes to the browser.
        var shown = (await RenderAsync(host, store)).Html;
        var shownAsked = (await RenderAsync(host, store, checkRates: true)).Html;

        foreach (var everything in new[] { opened, asked, shown, shownAsked })
        {
            // The page does show something: the test would be worth little on an empty one.
            Assert.Contains("Main account", everything);
            Assert.Contains("Called account", everything);
            Assert.Contains("inv-1", everything);
            Assert.Contains("inv-2", everything);
            Assert.DoesNotContain(credentials.ApiKey, everything);
            Assert.DoesNotContain(credentials.ApiSecret, everything);
            Assert.DoesNotContain(credentials.Passphrase!, everything);
            Assert.DoesNotContain(row.Credentials, everything);
            Assert.DoesNotContain(AccountService.MaskKey(credentials.ApiKey), everything);
            // The id of the account at the exchange, and the key the plugin files it under.
            Assert.DoesNotContain("uid-overview-0123456789", everything);
            Assert.DoesNotContain(account.AccountKey, everything);
            Assert.DoesNotContain(second.AccountKey, everything);
            // Where the payer pays is the invoice's business.
            Assert.DoesNotContain(reservation.Address!, everything);
            // The address the exchange calls and the secret its calls are signed with, plain and as stored.
            Assert.DoesNotContain(token!, everything);
            Assert.DoesNotContain(webhookSecret, everything);
            Assert.DoesNotContain(calledRow.WebhookToken!, everything);
            Assert.DoesNotContain(calledRow.WebhookSecret!, everything);
            Assert.DoesNotContain(called.AccountKey, everything);
        }
        Assert.DoesNotContain(credentials.ApiKey, host.Logs.Everything);
        Assert.DoesNotContain(credentials.ApiSecret, host.Logs.Everything);

        await host.PushHub.StopAllAsync();
    }
}
