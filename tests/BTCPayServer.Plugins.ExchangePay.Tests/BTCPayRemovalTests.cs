using System.Text.Json.Nodes;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Rating;
using BTCPayServer.Services.Invoices;
using Newtonsoft.Json.Linq;
using Npgsql;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The removal on BTCPay Server's own tables: what it takes out of stores, the store template, invoices
/// and payouts, what it leaves exactly as it was, and that BTCPay Server reads the same totals from an
/// invoice afterwards.
/// </summary>
public sealed class BTCPayRemovalTests
{
    private static readonly PaymentMethodId Usdt = Checkout.Id("USDT");
    private static readonly PaymentMethodId Usdc = Checkout.Id("USDC");
    private static readonly PaymentMethodId OnChain = PaymentMethodId.Parse("BTC-CHAIN");
    private static readonly string OurPayouts = PayoutNetworks.PayoutMethodIdOf("USDT");
    private const string OtherPayouts = "BTC-CHAIN";

    private static string[] PromptsOf(JsonObject invoice) =>
        invoice["prompts"]!.AsObject().Select(prompt => prompt.Key).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task A_store_loses_the_plugin_by_BTCPay_Server_s_own_save_and_a_store_without_it_is_not_written()
    {
        await using var server = await RemovalServer.StartAsync();
        var checkout = server.Checkout;
        var with = await server.AddStoreWithThePluginAsync("store-with");
        var without = await checkout.AddStoreAsync("store-without", [], blob => blob.GetOrCreateRateSettings(false).PreferredExchange = "kraken");
        without.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-another" });
        await checkout.SaveStoreAsync(without);
        var script = $"X_USD = {ExchangePayRates.CombinedId}(X_USD);";
        var scripted = await checkout.AddStoreAsync("store-scripted", [], blob =>
        {
            var rates = blob.GetOrCreateRateSettings(false);
            rates.RateScripting = true;
            rates.RateScript = script;
        });
        var untouched = new[] { await server.VersionAsync("Stores", without.Id), await server.VersionAsync("Stores", scripted.Id) };

        var before = await server.BTCPay.CountAsync();
        var cleaned = await server.BTCPay.CleanStoresAsync();

        Assert.Equal((1, 1, false), (before.Stores, before.StoresWithOwnScript, before.TemplateNamesPlugin));
        Assert.Equal(new StoresCleaned(1, false), cleaned);
        var after = (await server.Stores.FindStore(with.Id))!;
        Assert.Equal([OnChain], after.GetPaymentMethodConfigs().Keys);
        Assert.Equal("xpub-of-the-store", after.GetPaymentMethodConfigs()[OnChain]["accountDerivation"]!.Value<string>());
        Assert.Null(after.GetDefaultPaymentId());
        var blob = after.GetStoreBlob();
        Assert.Equal(OnChain, Assert.Single(blob.PaymentMethodCriteria).PaymentMethod);
        Assert.Null(blob.PrimaryRateSettings?.PreferredExchange);
        Assert.Equal(0.03m, blob.Spread);
        Assert.Equal("Test store store-with", after.StoreName);
        // The rest of BTCPay Server hears of it the way it hears of a save on the store's own settings page.
        Assert.Equal([with.Id], checkout.PublishedOf<StoreEvent.Updated>().Select(saved => saved.StoreId));
        // Neither of the other two was written, and the script is the store's own text.
        Assert.Equal(untouched, new[] { await server.VersionAsync("Stores", without.Id), await server.VersionAsync("Stores", scripted.Id) });
        Assert.Equal(script, (await server.Stores.FindStore(scripted.Id))!.GetStoreBlob().PrimaryRateSettings!.RateScript);

        var left = await server.BTCPay.CountAsync();
        Assert.Equal((0, 1), (left.Stores, left.StoresWithOwnScript));
        Assert.Equal(new StoresCleaned(0, false), await server.BTCPay.CleanStoresAsync());
        Assert.Single(checkout.PublishedOf<StoreEvent.Updated>());
    }

    [Fact]
    public async Task The_template_for_new_stores_loses_the_plugin_and_keeps_its_other_values()
    {
        await using var server = await RemovalServer.StartAsync();
        var template = new StoreData { StoreName = "A new shop", StoreWebsite = "https://shop.example" };
        var blob = template.GetStoreBlob();
        blob.DefaultCurrency = "EUR";
        blob.Spread = 0.01m;
        blob.PaymentMethodCriteria = [RemovalServer.Limit(Usdc, 5m), RemovalServer.Limit(OnChain, 900m)];
        blob.GetOrCreateRateSettings(true).PreferredExchange = ExchangePayRates.CombinedId;
        template.SetStoreBlob(blob);
        template.SetDefaultPaymentId(Usdt);
        await server.Stores.SetDefaultStoreTemplate(template);

        var before = await server.BTCPay.CountAsync();
        var cleaned = await server.BTCPay.CleanStoresAsync();

        Assert.Equal((0, true), (before.Stores, before.TemplateNamesPlugin));
        Assert.Equal(new StoresCleaned(0, true), cleaned);
        var after = await server.Stores.GetDefaultStoreTemplate();
        Assert.Null(after.GetDefaultPaymentId());
        Assert.Equal("A new shop", after.StoreName);
        Assert.Equal("https://shop.example", after.StoreWebsite);
        var kept = after.GetStoreBlob();
        Assert.Equal("EUR", kept.DefaultCurrency);
        Assert.Equal(0.01m, kept.Spread);
        Assert.Equal(OnChain, Assert.Single(kept.PaymentMethodCriteria).PaymentMethod);
        Assert.Null(kept.FallbackRateSettings?.PreferredExchange);
        Assert.False((await server.BTCPay.CountAsync()).TemplateNamesPlugin);
        Assert.Equal(new StoresCleaned(0, false), await server.BTCPay.CleanStoresAsync());
    }

    [Fact]
    public async Task A_server_without_a_template_gets_none_and_a_template_without_the_plugin_is_not_written()
    {
        await using var server = await RemovalServer.StartAsync();

        Assert.Equal(new StoresCleaned(0, false), await server.BTCPay.CleanStoresAsync());
        Assert.Equal(0L, await server.Database.ScalarAsync<long>("SELECT count(*) FROM \"Settings\""));

        var template = new StoreData { StoreName = "A new shop" };
        template.SetDefaultPaymentId(OnChain);
        await server.Stores.SetDefaultStoreTemplate(template);
        var version = await server.VersionAsync("Settings", "BTCPayServer.Services.PoliciesSettings");

        Assert.Equal(new StoresCleaned(0, false), await server.BTCPay.CleanStoresAsync());
        Assert.Equal(version, await server.VersionAsync("Settings", "BTCPayServer.Services.PoliciesSettings"));
        Assert.Equal(OnChain, (await server.Stores.GetDefaultStoreTemplate()).GetDefaultPaymentId());
    }

    [Fact]
    public async Task An_invoice_nobody_paid_through_the_plugin_loses_its_prompts_and_nothing_else()
    {
        await using var server = await RemovalServer.StartAsync();
        var checkout = server.Checkout;
        var store = await server.AddStoreWithThePluginAsync("store-1");
        await server.Host.AddAccountAsync(store.Id);
        var other = await checkout.AddStoreAsync("store-without", []);
        var unopened = await checkout.CreateInvoiceAsync(store, 25m);
        var open = await server.OpenInvoiceAsync(store, 40m);
        var foreign = await checkout.CreateInvoiceAsync(other, 10m);
        var foreignVersion = await server.VersionAsync("Invoices", foreign.Id);
        Assert.Equal([Usdc.ToString(), Usdt.ToString()], PromptsOf(await server.StoredInvoiceAsync(unopened.Id)));

        var before = await server.BTCPay.CountAsync();
        var cleaned = await server.BTCPay.CleanInvoicesAsync();

        // Only the one that shows an address stands in the way: nobody can pay to the other yet.
        Assert.Equal((2, 1, 0), (before.Invoices, before.OpenInvoices, before.Payments));
        Assert.Equal(new InvoicesCleaned(4, 0), cleaned);
        foreach (var id in new[] { unopened.Id, open.Id })
        {
            Assert.Empty(PromptsOf(await server.StoredInvoiceAsync(id)));
            var invoice = await checkout.InvoiceAsync(id);
            Assert.Empty(invoice.GetPaymentPrompts());
            Assert.Equal(InvoiceStatus.New, invoice.Status);
        }
        Assert.Equal(25m, (await checkout.InvoiceAsync(unopened.Id)).Price);
        Assert.Equal(foreignVersion, await server.VersionAsync("Invoices", foreign.Id));
        var left = await server.BTCPay.CountAsync();
        Assert.Equal((0, 0), (left.Invoices, left.OpenInvoices));
        Assert.Equal(new InvoicesCleaned(0, 0), await server.BTCPay.CleanInvoicesAsync());
    }

    [Fact]
    public async Task A_paid_invoice_keeps_the_prompt_it_was_paid_through_and_BTCPay_Server_reads_the_same_totals()
    {
        await using var server = await RemovalServer.StartAsync();
        var checkout = server.Checkout;
        var store = await server.AddStoreWithThePluginAsync("store-1");
        var account = await server.Host.AddAccountAsync(store.Id);
        var paid = await server.PaidInvoiceAsync(store, account, "dep-1", 40m);
        // The store took gift cards when the invoice was made: its prompt says of which exchanges.
        await server.Database.ExecuteAsync(
            $"UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\", '{{prompts,{Usdt},details,giftCards}}', '[\"whitebit\"]') WHERE \"Id\" = '{paid.Id}'");
        var before = await checkout.InvoiceAsync(paid.Id);
        var address = before.GetPaymentPrompt(Usdt)!.Destination;
        var details = (JObject)before.GetPaymentPrompt(Usdt)!.Details;
        Assert.All(new[] { "exchange", "accountId", "reservationId", "giftCards", "address", "networkId" }, name => Assert.NotNull(details[name]));
        var payments = "SELECT string_agg(xmin::text || \"Blob2\"::text, ',') FROM \"Payments\" WHERE \"InvoiceDataId\" = '" + paid.Id + "'";
        var paymentsBefore = await server.Database.ScalarAsync<string>(payments);

        var counted = await server.BTCPay.CountAsync();
        var cleaned = await server.BTCPay.CleanInvoicesAsync();

        Assert.Equal((1, 0, 1, 0), (counted.Invoices, counted.OpenInvoices, counted.Payments, counted.UnsettledPayments));
        // The prompt of the asset nobody paid in goes, the paid one stays.
        Assert.Equal(new InvoicesCleaned(1, 1), cleaned);
        var stored = await server.StoredInvoiceAsync(paid.Id);
        Assert.Equal([Usdt.ToString()], PromptsOf(stored));
        // No other method's prompt stands beside it: the invoice gets no default method.
        Assert.Null(stored["defaultPaymentMethod"]);
        var after = await checkout.InvoiceAsync(paid.Id);
        var kept = (JObject)after.GetPaymentPrompt(Usdt)!.Details;
        Assert.All(new[] { "exchange", "accountId", "accountLabel", "reservationId", "giftCards" }, name => Assert.Null(kept[name]));
        Assert.Equal(details["address"], kept["address"]);
        Assert.Equal(details["networkId"], kept["networkId"]);
        Assert.Equal(address, after.GetPaymentPrompt(Usdt)!.Destination);
        // What BTCPay Server works out from the prompts and the payments together.
        Assert.Equal(InvoiceStatus.Settled, after.Status);
        Assert.Equal(40m, after.PaidAmount.Net);
        Assert.Equal((before.PaidAmount.Net, before.PaidAmount.Gross, before.NetSettled, before.NetDue),
            (after.PaidAmount.Net, after.PaidAmount.Gross, after.NetSettled, after.NetDue));
        Assert.Equal(before.GetPayments(false).Select(payment => (payment.Id, payment.Value, payment.Status)),
            after.GetPayments(false).Select(payment => (payment.Id, payment.Value, payment.Status)));
        Assert.Equal(paymentsBefore, await server.Database.ScalarAsync<string>(payments));
        // The invoice is still found by the address it was paid to.
        var found = await checkout.Invoices.GetInvoices(new InvoiceQuery { StoreId = [store.Id], TextSearch = address });
        Assert.Equal(paid.Id, Assert.Single(found).Id);

        var left = await server.BTCPay.CountAsync();
        Assert.Equal((1, 1), (left.Invoices, left.Payments));
        Assert.Equal(new InvoicesCleaned(0, 1), await server.BTCPay.CleanInvoicesAsync());
    }

    [Fact]
    public async Task Beside_a_prompt_of_another_method_the_paid_prompt_becomes_the_default_BTCPay_Server_reads()
    {
        await using var server = await RemovalServer.StartAsync();
        var store = await server.AddStoreWithThePluginAsync("store-1");
        var account = await server.Host.AddAccountAsync(store.Id);
        var paid = await server.PaidInvoiceAsync(store, account, "dep-1", 40m);
        await server.Database.ExecuteAsync(
            "UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\", '{prompts,BTC-CHAIN}', "
            + "'{\"currency\": \"BTC\", \"divisibility\": 8, \"inactive\": true}') WHERE \"Id\" = '" + paid.Id + "'");

        var cleaned = await server.BTCPay.CleanInvoicesAsync();

        Assert.Equal(new InvoicesCleaned(1, 1), cleaned);
        var stored = await server.StoredInvoiceAsync(paid.Id);
        Assert.Equal([OnChain.ToString(), Usdt.ToString()], PromptsOf(stored));
        Assert.Equal(Usdt.ToString(), stored["defaultPaymentMethod"]!.GetValue<string>());
        Assert.True(stored["prompts"]!["BTC-CHAIN"]!["inactive"]!.GetValue<bool>());
        // The name the removal writes is the one BTCPay Server reads the default from.
        var invoice = await server.Checkout.InvoiceAsync(paid.Id);
        Assert.Equal(Usdt, invoice.DefaultPaymentMethod);
        Assert.Equal(InvoiceStatus.Settled, invoice.Status);
        Assert.Equal(new InvoicesCleaned(0, 1), await server.BTCPay.CleanInvoicesAsync());
    }

    [Fact]
    public async Task An_invoice_somebody_else_saved_in_between_is_read_again_and_keeps_what_was_saved()
    {
        await using var server = await RemovalServer.StartAsync();
        var store = await server.AddStoreWithThePluginAsync("store-1");
        var first = await server.Checkout.CreateInvoiceAsync(store, 25m);
        var second = await server.Checkout.CreateInvoiceAsync(store, 30m);
        // Every write of an invoice waits for a lock the test holds: the removal stops in the middle of
        // its batch, with one of the two invoices written and the other not yet.
        const string Gate = "424242";
        await server.Database.ExecuteAsync(
            "CREATE FUNCTION wait_for_the_test() RETURNS trigger LANGUAGE plpgsql AS "
            + "$$ BEGIN PERFORM pg_advisory_xact_lock(" + Gate + "); RETURN NEW; END $$; "
            + "CREATE TRIGGER wait_for_the_test BEFORE UPDATE ON \"Invoices\" FOR EACH ROW EXECUTE FUNCTION wait_for_the_test();");
        await using var holder = new NpgsqlConnection(server.Database.ConnectionString);
        await holder.OpenAsync();
        async Task<object?> OnHolderAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, holder);
            return await command.ExecuteScalarAsync();
        }
        await OnHolderAsync("SELECT pg_advisory_lock(" + Gate + ")");

        var cleaning = Task.Run(() => server.BTCPay.CleanInvoicesAsync());
        var until = DateTime.UtcNow.AddSeconds(30);
        // The list of locks is the whole server's: only a wait for this lock in this database says the
        // removal is at its write, not a wait of a test that runs beside this one.
        const string WaitingAtTheGate =
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND classid = 0 AND objid = " + Gate
            + " AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        while (await server.Database.ScalarAsync<long>(WaitingAtTheGate) == 0)
        {
            Assert.True(DateTime.UtcNow < until, "The removal never came to write an invoice.");
            Assert.False(cleaning.IsCompleted, "The removal ended without waiting for the lock.");
            await Task.Delay(20);
        }
        // Somebody saves the invoice the removal has not written yet. The session that holds the lock
        // passes its own gate.
        var saved = await OnHolderAsync(
            "WITH written AS (UPDATE \"Invoices\" SET \"Blob2\" = \"Blob2\" || '{\"savedInBetween\": true}' "
            + "WHERE \"Id\" IN (SELECT \"Id\" FROM \"Invoices\" FOR UPDATE SKIP LOCKED) RETURNING \"Id\") SELECT count(*) FROM written");
        Assert.Equal(1L, saved);
        await OnHolderAsync("SELECT pg_advisory_unlock(" + Gate + ")");

        var cleaned = await cleaning.WaitAsync(TimeSpan.FromSeconds(30));

        // Each prompt is counted once, however often its batch was taken.
        Assert.Equal(new InvoicesCleaned(4, 0), cleaned);
        var stored = new[] { await server.StoredInvoiceAsync(first.Id), await server.StoredInvoiceAsync(second.Id) };
        Assert.All(stored, invoice => Assert.Empty(PromptsOf(invoice)));
        Assert.Single(stored, invoice => invoice["savedInBetween"] is not null);
    }

    [Fact]
    public async Task Waiting_payouts_of_the_plugin_are_cancelled_by_BTCPay_Server_and_no_other_payout_is_touched()
    {
        await using var server = await RemovalServer.StartAsync();
        var store = await server.Checkout.AddStoreAsync("store-1");
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingApproval, OurPayouts, "ours-to-approve");
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingPayment, OurPayouts, "ours-to-pay");
        await server.AddPayoutsAsync(store.Id, PayoutState.InProgress, OurPayouts, "ours-under-way");
        await server.AddPayoutsAsync(store.Id, PayoutState.Completed, OurPayouts, "ours-paid");
        await server.AddPayoutsAsync(store.Id, PayoutState.Cancelled, OurPayouts, "ours-cancelled");
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingApproval, OtherPayouts, "other-to-approve");
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingPayment, OtherPayouts, "other-to-pay");
        // More of them than the removal takes at once.
        var many = Enumerable.Range(1, 430).Select(number => $"many-{number:D4}").ToArray();
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingPayment, OurPayouts, many);
        var others = new[] { "other-to-approve", "other-to-pay", "ours-under-way", "ours-paid", "ours-cancelled" };
        var versions = new List<string>();
        foreach (var id in others)
            versions.Add(await server.VersionAsync("Payouts", id));

        var before = await server.BTCPay.CountAsync();
        var cleaned = await server.BTCPay.CancelPayoutsAsync();

        Assert.Equal((432, 1, 1), (before.PayoutsWaiting, before.PayoutsInProgress, before.PayoutsCompleted));
        Assert.Equal(new PayoutsCleaned(432, 1), cleaned);
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync("ours-to-approve"));
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync("ours-to-pay"));
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync(many[0]));
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync(many[^1]));
        Assert.Equal(PayoutState.InProgress, await server.PayoutStateAsync("ours-under-way"));
        Assert.Equal(PayoutState.Completed, await server.PayoutStateAsync("ours-paid"));
        Assert.Equal(PayoutState.AwaitingApproval, await server.PayoutStateAsync("other-to-approve"));
        Assert.Equal(PayoutState.AwaitingPayment, await server.PayoutStateAsync("other-to-pay"));
        for (var i = 0; i < others.Length; i++)
            Assert.Equal(versions[i], await server.VersionAsync("Payouts", others[i]));
        // BTCPay Server's own service cancelled them: it tells of each, as when a person cancels one.
        var told = server.Checkout.PublishedOf<PayoutEvent>();
        Assert.Equal(432, told.Count);
        Assert.All(told, payout => Assert.Equal(PayoutEvent.PayoutEventType.Updated, payout.Type));
        Assert.Contains(told, payout => payout.Payout.Id == "ours-to-approve");

        var left = await server.BTCPay.CountAsync();
        Assert.Equal((0, 1, 1), (left.PayoutsWaiting, left.PayoutsInProgress, left.PayoutsCompleted));
        Assert.Equal(new PayoutsCleaned(0, 1), await server.BTCPay.CancelPayoutsAsync());
    }

    [Fact]
    public async Task On_BTCPay_Server_s_own_tables_the_removal_leaves_the_database_of_a_server_that_never_had_the_plugin()
    {
        await using var server = await RemovalServer.StartAsync();
        await using var never = await DatabaseWithoutThePlugin.CreateAsync(withBTCPayServer: true);
        var store = await server.AddStoreWithThePluginAsync("store-1");
        var account = await server.Host.AddAccountAsync(store.Id);
        var paid = await server.PaidInvoiceAsync(store, account, "dep-1", 40m);
        // The first account still keeps its address for the paid invoice; the open one waits on a second.
        await server.Host.AddAccountAsync(store.Id);
        var open = await server.OpenInvoiceAsync(store, 25m);
        await server.AddPayoutsAsync(store.Id, PayoutState.AwaitingPayment, OurPayouts, "ours-to-pay");
        await server.AddPayoutsAsync(store.Id, PayoutState.Completed, OurPayouts, "ours-paid");
        var removal = server.Removal();

        var preview = await removal.PreviewAsync();
        Assert.True(removal.Start());
        await removal.Run;

        Assert.True(preview.InTheWay);
        Assert.Equal((2, 1, 1), (preview.Accounts, preview.Deposits, preview.BTCPay.OpenInvoices));
        var progress = removal.Progress;
        Assert.True(progress.Stage == RemovalStage.Done, progress.Error);
        Assert.Equal(new StoresCleaned(1, false), progress.Stores);
        Assert.Equal(new PayoutsCleaned(1, 0), progress.Payouts);
        // Two prompts of the open invoice and the unpaid one of the paid invoice go; the paid one stays.
        Assert.Equal(new InvoicesCleaned(3, 1), progress.Invoices);
        Assert.True(progress.TablesDropped);
        Assert.True(server.Uninstall.Queued);
        Assert.Equal(await DatabaseCatalog.ReadAsync(never.ConnectionString), await DatabaseCatalog.ReadAsync(server.Database.ConnectionString));
        // What still names the plugin in BTCPay Server's rows is what the invoice's history needs.
        const string named = "::text ILIKE '%exchangepay%'";
        Assert.Equal(0L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Stores\" WHERE \"DerivationStrategies\"{named} OR \"StoreBlob\"{named} OR \"DefaultCrypto\"{named}"));
        Assert.Equal(paid.Id, await server.Database.ScalarAsync<string>($"SELECT string_agg(\"Id\", ',') FROM \"Invoices\" WHERE \"Blob2\"{named}"));
        Assert.Empty(PromptsOf(await server.StoredInvoiceAsync(open.Id)));
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync("ours-to-pay"));
        Assert.Equal(PayoutState.Completed, await server.PayoutStateAsync("ours-paid"));
        Assert.Equal(InvoiceStatus.Settled, (await server.Checkout.InvoiceAsync(paid.Id)).Status);
    }
}
