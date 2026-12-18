using System.Net;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class AccountPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-pages";
    private const string Other = "store-other";
    private const string Secret = "S3CRET-api-secret-value";
    private const string Passphrase = "P4SS-phrase-value";

    private static UIExchangePayAccountsController Controller(TestHost host, string store = Store) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), store);

    private static string NewKey(TestHost host, Action<FakeExchange>? configure = null)
    {
        var key = "KEY-" + Guid.NewGuid().ToString("N");
        var fake = new FakeExchange { Uid = "uid-" + Guid.NewGuid().ToString("N")[..8] }.Offer("USDT", "tron", "TRX");
        configure?.Invoke(fake);
        host.Exchanges.Register(key, fake);
        return key;
    }

    private static AccountFormInput Input(string exchange, string key, Action<AccountFormInput>? change = null)
    {
        var input = new AccountFormInput
        {
            Exchange = exchange, Label = "Till 1", Enabled = true, ApiKey = key, ApiSecret = Secret, Passphrase = Passphrase
        };
        change?.Invoke(input);
        return input;
    }

    // ---- List and order ------------------------------------------------------------------------

    [Fact]
    public async Task The_list_shows_the_accounts_of_the_store_in_their_order_with_a_masked_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, "binance", label: "First");
        var second = await host.AddAccountAsync(Store, "okx", label: "Second", enabled: false);
        await host.AddAccountAsync(Other, "binance", label: "Foreign");
        await host.AccountMarks.MarkErrorAsync(second.Id, "The exchange could not be reached.", false);

        var controller = Controller(host);
        var result = await controller.Accounts();

        Assert.Equal("/Views/ExchangePay/Accounts.cshtml", Pages.ViewName(result));
        var model = Pages.Model<AccountsViewModel>(result);
        Assert.Equal(["First", "Second"], model.Accounts.Select(a => a.Label));
        Assert.Equal("Binance", model.Accounts[0].ExchangeName);
        Assert.False(model.Accounts[1].Enabled);
        Assert.Equal("The exchange could not be reached.", model.Accounts[1].LastError);
        Assert.Equal(first.ApiKey[..4] + "***", model.Accounts[0].KeyHint);
        Assert.Equal(1, model.Accounts[0].AssetCount);
        var everything = Pages.Everything(controller, result);
        Assert.DoesNotContain(first.ApiKey, everything);
        Assert.DoesNotContain(second.ApiKey, everything);
    }

    [Fact]
    public async Task Dragging_saves_the_whole_order_and_ignores_accounts_of_other_stores()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store, label: "A");
        var b = await host.AddAccountAsync(Store, label: "B");
        var c = await host.AddAccountAsync(Store, label: "C");
        var foreign = await host.AddAccountAsync(Other, label: "Foreign 1");
        var foreign2 = await host.AddAccountAsync(Other, label: "Foreign 2");

        Pages.Redirect(await Controller(host).Reorder([c.Id, foreign2.Id, a.Id, b.Id, foreign.Id]), "Accounts");

        Assert.Equal(["C", "A", "B"], (await host.Accounts.ListAsync(Store)).Select(x => x.Label));
        Assert.Equal(["Foreign 1", "Foreign 2"], (await host.Accounts.ListAsync(Other)).Select(x => x.Label));
    }

    [Fact]
    public async Task The_buttons_move_an_account_one_step_and_stop_at_the_ends()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store, label: "A");
        var b = await host.AddAccountAsync(Store, label: "B");
        var c = await host.AddAccountAsync(Store, label: "C");
        var foreign = await host.AddAccountAsync(Other, label: "Foreign");

        Pages.Redirect(await Controller(host).Move(c.Id, "up"), "Accounts");
        Assert.Equal(["A", "C", "B"], (await host.Accounts.ListAsync(Store)).Select(x => x.Label));
        await Controller(host).Move(a.Id, "down");
        Assert.Equal(["C", "A", "B"], (await host.Accounts.ListAsync(Store)).Select(x => x.Label));
        await Controller(host).Move(c.Id, "up");
        await Controller(host).Move(b.Id, "down");
        Assert.Equal(["C", "A", "B"], (await host.Accounts.ListAsync(Store)).Select(x => x.Label));

        Assert.IsType<NotFoundResult>(await Controller(host).Move(foreign.Id, "up"));
    }

    // ---- Add -----------------------------------------------------------------------------------

    [Fact]
    public async Task Adding_starts_with_the_exchange_and_then_shows_the_fields_that_exchange_needs()
    {
        await using var host = await TestHost.CreateAsync(database);

        var choice = Pages.Model<ExchangeChoiceViewModel>(Controller(host).NewAccount((string?)null));
        Assert.Equal(11, choice.Exchanges.Count);
        Assert.Contains(choice.Exchanges, e => e is { Id: "kraken", Name: "Kraken" });

        var okx = Pages.Model<AccountFormViewModel>(Controller(host).NewAccount("okx"));
        Assert.True(okx.IsNew);
        Assert.True(okx.NeedsPassphrase);
        Assert.False(okx.WantsCountry);
        Assert.False(okx.HasWebhook);
        Assert.True(okx.Regions.Count > 1);
        Assert.Equal(okx.Regions[0].Id, okx.Region);
        Assert.NotEmpty(okx.KeyHints);

        var kraken = Pages.Model<AccountFormViewModel>(Controller(host).NewAccount("kraken"));
        // Kraken uses the country to tell which markets an account may sell on, so its form asks for it.
        Assert.True(kraken.WantsCountry);
        Assert.False(kraken.NeedsPassphrase);

        var whitebit = Pages.Model<AccountFormViewModel>(Controller(host).NewAccount("whitebit"));
        Assert.True(whitebit.HasWebhook);
        Assert.NotEmpty(whitebit.WebhookHints);
        Assert.Null(whitebit.WebhookAddressWithoutToken);

        Assert.IsType<NotFoundResult>(Controller(host).NewAccount("nowhere"));
    }

    [Fact]
    public async Task A_new_account_is_saved_for_the_store_of_the_route_and_nothing_secret_travels_on()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host);
        var controller = Controller(host);

        var result = await controller.NewAccount(Input("okx", key, i => i.Region = "eea"));

        Pages.Redirect(result, "Accounts");
        var account = Assert.Single(await host.Accounts.ListAsync(Store));
        Assert.Equal("okx", account.Exchange);
        Assert.Equal("eea", account.Region);
        Assert.Equal("Till 1", account.Label);
        Assert.True(account.HasPassphrase);
        Assert.Empty(await host.Accounts.ListAsync(Other));
        Assert.Contains("connected", Pages.StatusText(controller));
        AssertNoSecret(Pages.Everything(controller, result), key);
    }

    [Fact]
    public async Task A_refused_key_shows_the_reason_and_gives_back_the_form_without_what_was_typed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host, fake => fake.AccountError =
            new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "50111", $"Invalid key {Secret} {Passphrase}"));
        var controller = Controller(host);
        foreach (var field in AccountFormInput.SecretFields)
            controller.ModelState.SetModelValue(field, Secret, Secret);

        var result = await controller.NewAccount(Input("okx", key, i => i.WebhookSecret = Secret));

        var form = Pages.Model<AccountFormViewModel>(result);
        Assert.True(form.IsNew);
        Assert.Equal("Till 1", form.Label);
        Assert.False(form.HasSavedKey);
        Assert.False(controller.ModelState.IsValid);
        Assert.Empty(await host.Accounts.ListAsync(Store));
        AssertNoSecret(Pages.Everything(controller, result), key);
    }

    [Fact]
    public async Task Only_the_Kraken_form_asks_for_a_country_and_a_country_sent_to_another_exchange_is_dropped()
    {
        // Kraken uses the country for the markets an account may trade on, and an account can now sell,
        // so its form asks for it. Every other exchange drops a country that is sent all the same.
        await using var host = await TestHost.CreateAsync(database);

        Pages.Redirect(await Controller(host).NewAccount(Input("kraken", NewKey(host), i => i.Country = "de")), "Accounts");
        Assert.NotEmpty(host.Exchanges.Created);
        Assert.All(host.Exchanges.Created, options => Assert.Equal("DE", options.Country));
        var kraken = Assert.Single(await host.Accounts.ListAsync(Store));
        Assert.Equal("DE", kraken.Country);
        Assert.Equal("DE", Pages.Model<AccountFormViewModel>(await Controller(host).EditAccount(kraken.Id)).Country);

        host.Exchanges.Created.Clear();
        Pages.Redirect(await Controller(host).NewAccount(Input("binance", NewKey(host), i => i.Country = "Germany")), "Accounts");
        Assert.NotEmpty(host.Exchanges.Created);
        Assert.All(host.Exchanges.Created, options => Assert.Null(options.Country));
    }

    // ---- Edit ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_edit_form_says_a_key_is_saved_and_never_carries_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host);
        await Controller(host).NewAccount(Input("okx", key));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        var controller = Controller(host);

        var result = await controller.EditAccount(id);

        var form = Pages.Model<AccountFormViewModel>(result);
        Assert.False(form.IsNew);
        Assert.True(form.HasSavedKey);
        Assert.True(form.HasSavedPassphrase);
        Assert.Equal(key[..4] + "***", form.SavedKeyHint);
        AssertNoSecret(Pages.Everything(controller, result), key);
        Assert.DoesNotContain(typeof(AccountFormViewModel).GetProperties(), p =>
            p.Name.Contains("Secret", StringComparison.Ordinal) && p.PropertyType == typeof(string) ||
            p.Name is "ApiKey" or "Passphrase" or "Token" or "Credentials");
    }

    [Fact]
    public async Task Saving_without_typing_the_secret_keeps_the_saved_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host);
        await Controller(host).NewAccount(Input("okx", key));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        var before = (await host.AccountRowAsync(id)).Credentials;
        host.Exchanges.Created.Clear();
        var controller = Controller(host);

        var result = await controller.EditAccount(id, new AccountFormInput
        {
            Label = "Renamed", Enabled = false, Region = "global", ApiKey = " ", ApiSecret = null, Passphrase = ""
        });

        Pages.Redirect(result, "EditAccount");
        var row = await host.AccountRowAsync(id);
        Assert.Equal(before, row.Credentials);
        Assert.Equal("Renamed", row.Label);
        // The form has no choice of role: an account connected here receives payments.
        Assert.Equal(AccountRole.Receive, row.Role);
        Assert.False(row.Enabled);
        // Nothing about the key changed, so the exchange was not asked again.
        Assert.Empty(host.Exchanges.Created);
        Assert.True(host.Secrets.TryUnprotectCredentials(row.Credentials, out var stored));
        Assert.Equal(new ExchangeCredentials(key, Secret, Passphrase), stored);
    }

    [Fact]
    public async Task A_typed_key_replaces_the_saved_one_after_the_exchange_accepted_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var uid = "same-account";
        var key = NewKey(host, fake => fake.Uid = uid);
        await Controller(host).NewAccount(Input("okx", key));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        var newKey = NewKey(host, fake => fake.Uid = uid);
        var controller = Controller(host);

        var result = await controller.EditAccount(id, Input("okx", newKey, i => { i.ApiSecret = "NEW-" + Secret; i.Label = "Till 1"; }));

        Pages.Redirect(result, "EditAccount");
        Assert.True(host.Secrets.TryUnprotectCredentials((await host.AccountRowAsync(id)).Credentials, out var stored));
        Assert.Equal(newKey, stored.ApiKey);
        Assert.Equal("NEW-" + Secret, stored.ApiSecret);
        AssertNoSecret(Pages.Everything(controller, result), newKey);

        // A key of another exchange account is refused and the saved key stays.
        var foreignKey = NewKey(host, fake => fake.Uid = "another-account");
        var refusing = Controller(host);
        var refused = await refusing.EditAccount(id, Input("okx", foreignKey));
        Assert.True(Pages.Model<AccountFormViewModel>(refused).HasSavedKey);
        Assert.False(refusing.ModelState.IsValid);
        Assert.True(host.Secrets.TryUnprotectCredentials((await host.AccountRowAsync(id)).Credentials, out stored));
        Assert.Equal(newKey, stored.ApiKey);
        AssertNoSecret(Pages.Everything(refusing, refused), foreignKey);
    }

    [Fact]
    public async Task An_account_of_another_store_is_not_found_by_any_action()
    {
        await using var host = await TestHost.CreateAsync(database);
        var foreign = await host.AddAccountAsync(Other, "whitebit", label: "Foreign");
        var before = await host.AccountRowAsync(foreign.Id);

        Assert.IsType<NotFoundResult>(await Controller(host).EditAccount(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).EditAccount(foreign.Id, new AccountFormInput { Label = "Mine now" }));
        Assert.IsType<NotFoundResult>(await Controller(host).TestKey(new AccountFormInput { Id = foreign.Id }));
        Assert.IsType<NotFoundResult>(await Controller(host).DeleteAccount(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).DeleteAccountPost(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).NewWebhookToken(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).RefreshAccount(foreign.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).EditAccount("no-such-account"));

        var after = await host.AccountRowAsync(foreign.Id);
        Assert.Equal(before.Label, after.Label);
        Assert.Equal(before.WebhookToken, after.WebhookToken);
        Assert.Equal(before.CatalogueAt, after.CatalogueAt);
    }

    // ---- Delete --------------------------------------------------------------------------------

    [Fact]
    public async Task Deleting_asks_first_and_then_removes_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "<strong>Bold</strong>");

        var asked = await Controller(host).DeleteAccount(account.Id);
        Assert.Equal("Confirm", Pages.ViewName(asked));
        var confirm = Pages.Model<ConfirmModel>(asked);
        Assert.Contains("<strong>Bold</strong>", confirm.Description);
        // The label is the merchant's text and must be printed as text.
        Assert.False(confirm.DescriptionHtml);
        Assert.Single(await host.Accounts.ListAsync(Store));

        var controller = Controller(host);
        Pages.Redirect(await controller.DeleteAccountPost(account.Id), "Accounts");
        Assert.Empty(await host.Accounts.ListAsync(Store));
        Assert.Contains("deleted", Pages.StatusText(controller));
    }

    [Fact]
    public async Task An_account_an_open_invoice_waits_on_is_not_deleted_and_the_page_says_why()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var controller = Controller(host);

        Pages.Redirect(await controller.DeleteAccountPost(account.Id), "Accounts");

        Assert.Single(await host.Accounts.ListAsync(Store));
        Assert.Contains("An invoice still holds this account.", Pages.StatusText(controller));
    }

    // ---- Key test ------------------------------------------------------------------------------

    [Fact]
    public async Task Testing_a_typed_key_says_what_it_may_do_and_saves_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host, fake => fake.Permissions = new KeyPermissionReport { CanRead = true, CanTrade = true, CanWithdraw = false, IpRestricted = false });
        var controller = Controller(host);

        var result = await controller.TestKey(Input("okx", key));

        var form = Pages.Model<AccountFormViewModel>(result);
        var test = form.KeyTest!;
        Assert.True(test.Ok);
        Assert.False(test.TestedSavedKey);
        Assert.True(test.CanRead);
        Assert.True(test.CanTrade);
        Assert.False(test.CanWithdraw);
        Assert.True(test.MoreRightsThanNeeded);
        Assert.Contains(test.Warnings, w => w.Contains("can trade", StringComparison.Ordinal));
        Assert.Empty(await host.Accounts.ListAsync(Store));
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        AssertNoSecret(Pages.Everything(controller, result), key);
    }

    [Fact]
    public async Task Testing_with_nothing_typed_and_nothing_saved_asks_no_exchange_and_says_what_is_missing()
    {
        await using var host = await TestHost.CreateAsync(database);

        var test = Pages.Model<AccountFormViewModel>(await Controller(host).TestKey(new AccountFormInput { Exchange = "okx" })).KeyTest!;

        Assert.False(test.Ok);
        Assert.True(test.NothingToTest);
        Assert.Contains("The API key is missing.", test.Errors);
        Assert.Empty(host.Exchanges.Created);
    }

    [Fact]
    public async Task A_read_only_key_passes_without_a_warning_about_rights()
    {
        await using var host = await TestHost.CreateAsync(database);
        var test = Pages.Model<AccountFormViewModel>(await Controller(host).TestKey(Input("binance", NewKey(host)))).KeyTest!;

        Assert.True(test.Ok);
        Assert.False(test.MoreRightsThanNeeded);
        Assert.Empty(test.Errors);
        Assert.Empty(test.Warnings);
    }

    [Fact]
    public async Task A_key_that_cannot_read_or_can_withdraw_from_anywhere_fails_the_test_with_the_missing_right()
    {
        await using var host = await TestHost.CreateAsync(database);
        var blind = NewKey(host, fake => fake.Permissions = new KeyPermissionReport { CanRead = false, CanTrade = false, CanWithdraw = false });
        var open = NewKey(host, fake => fake.Permissions = new KeyPermissionReport { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = false });

        var blindTest = Pages.Model<AccountFormViewModel>(await Controller(host).TestKey(Input("binance", blind))).KeyTest!;
        Assert.False(blindTest.Ok);
        Assert.Contains("This key can't read the account.", blindTest.Errors);

        var openTest = Pages.Model<AccountFormViewModel>(await Controller(host).TestKey(Input("binance", open))).KeyTest!;
        Assert.False(openTest.Ok);
        Assert.True(openTest.MoreRightsThanNeeded);
        Assert.Contains(openTest.Errors, e => e.Contains("can withdraw", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_saved_key_is_tested_where_it_is_kept_and_the_background_request_gets_only_the_result()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host);
        await Controller(host).NewAccount(Input("kraken", key));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        host.Exchanges.Created.Clear();
        var controller = Controller(host);
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.TestKey(new AccountFormInput { Id = id, Exchange = "binance" });

        Assert.Equal("/Views/ExchangePay/_KeyTest.cshtml", Pages.ViewName(result));
        var test = Pages.Model<KeyTestViewModel>(result);
        Assert.True(test.Ok);
        Assert.True(test.TestedSavedKey);
        var options = Assert.Single(host.Exchanges.Created);
        Assert.Equal(ExchangeKind.Kraken, options.Exchange);
        AssertNoSecret(Pages.Everything(controller, result), key);
    }

    [Fact]
    public async Task An_exchange_error_is_shown_in_plain_words_without_the_raw_answer_or_the_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host, fake => fake.AccountError = new HttpRequestException($"GET https://exchange.example/api?key={Secret} failed"));
        var slow = NewKey(host, fake => fake.AccountError = new OperationCanceledException());
        var controller = Controller(host);

        var result = await controller.TestKey(Input("binance", key));
        var test = Pages.Model<AccountFormViewModel>(result).KeyTest!;
        Assert.False(test.Ok);
        Assert.Equal(["The exchange could not be reached."], test.Errors);
        AssertNoSecret(Pages.Everything(controller, result), key);

        var slowTest = Pages.Model<AccountFormViewModel>(await Controller(host).TestKey(Input("binance", slow))).KeyTest!;
        Assert.Equal(["The exchange did not answer in time."], slowTest.Errors);
    }

    [Fact]
    public async Task A_page_stops_waiting_for_an_exchange_when_its_own_time_is_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        // An exchange that never answers: only the page's own deadline ends the wait.
        var silent = NewKey(host, fake => fake.BeforeAccount = token => Task.Delay(Timeout.Infinite, token));
        var controller = Controller(host);
        controller.ExchangeTimeout = TimeSpan.FromMilliseconds(50);

        var test = Pages.Model<AccountFormViewModel>(await controller.TestKey(Input("binance", silent))).KeyTest!;

        Assert.False(test.Ok);
        Assert.Equal(["The exchange did not answer in time."], test.Errors);
    }

    [Fact]
    public async Task A_key_that_could_not_be_checked_in_time_saves_nothing_and_the_form_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var silent = NewKey(host, fake => fake.BeforeAccount = token => Task.Delay(Timeout.Infinite, token));
        var adding = Controller(host);
        adding.ExchangeTimeout = TimeSpan.FromMilliseconds(50);

        var added = await adding.NewAccount(Input("binance", silent));

        Assert.True(Pages.Model<AccountFormViewModel>(added).IsNew);
        Assert.Contains(adding.ModelState[string.Empty]!.Errors, e => e.ErrorMessage.Contains("Nothing was saved", StringComparison.Ordinal));
        Assert.Empty(await host.Accounts.ListAsync(Store));
        AssertNoSecret(Pages.Everything(adding, added), silent);

        // The same on an account that exists: the saved key and the label stay as they were.
        var key = NewKey(host);
        await Controller(host).NewAccount(Input("binance", key));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        var before = await host.AccountRowAsync(id);
        var editing = Controller(host);
        editing.ExchangeTimeout = TimeSpan.FromMilliseconds(50);

        var edited = await editing.EditAccount(id, Input("binance", silent, i => i.Label = "Renamed"));

        Assert.False(Pages.Model<AccountFormViewModel>(edited).IsNew);
        Assert.Contains(editing.ModelState[string.Empty]!.Errors, e => e.ErrorMessage.Contains("Nothing was saved", StringComparison.Ordinal));
        var after = await host.AccountRowAsync(id);
        Assert.Equal(before.Credentials, after.Credentials);
        Assert.Equal(before.Label, after.Label);
    }

    [Fact]
    public async Task An_account_whose_assets_take_long_to_read_is_saved_and_the_page_says_they_are_still_being_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host, fake => fake.BeforeNetworks = token => Task.Delay(Timeout.Infinite, token));
        var controller = Controller(host);
        controller.ExchangeTimeout = TimeSpan.FromMilliseconds(300);

        var result = await controller.NewAccount(Input("binance", key));

        Pages.Redirect(result, "Accounts");
        var account = Assert.Single(await host.Accounts.ListAsync(Store));
        Assert.Null(account.CatalogueAt);
        var status = Pages.StatusText(controller);
        Assert.Contains("was connected", status);
        // The read was not given up with the page: it goes on and stores what it finds.
        Assert.Contains("The account was saved; its assets and networks are still being read from the exchange and appear when that is done.", status);
        Assert.Null(account.LastError);
    }

    // ---- Webhook and refresh -------------------------------------------------------------------

    [Fact]
    public async Task The_webhook_address_is_shown_once_when_it_is_made_and_never_read_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var key = NewKey(host);
        var added = await Controller(host).NewAccount(Input("whitebit", key, i => i.WebhookSecret = Secret));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        // An exchange with webhooks goes on to the account's page, where the address is made.
        Assert.Equal(id, Pages.Redirect(added, "EditAccount").RouteValues!["accountId"]);
        var first = await host.Accounts.GetWebhookTokenAsync(Store, id);

        var viewing = Controller(host);
        var shown = await viewing.EditAccount(id);
        var form = Pages.Model<AccountFormViewModel>(shown);
        Assert.True(form.HasWebhook);
        Assert.True(form.HasSavedWebhookSecret);
        Assert.Null(form.NewWebhookAddress);
        Assert.Equal($"{Pages.Root}/plugins/exchangepay/webhook/{id}/", form.WebhookAddressWithoutToken);
        Assert.DoesNotContain(first!, Pages.Everything(viewing, shown));
        AssertNoSecret(Pages.Everything(viewing, shown), key);

        var making = Controller(host);
        var made = await making.NewWebhookToken(id);
        var token = await host.Accounts.GetWebhookTokenAsync(Store, id);
        Assert.NotEqual(first, token);
        Assert.Equal($"{Pages.Root}/plugins/exchangepay/webhook/{id}/{token}", Pages.Model<AccountFormViewModel>(made).NewWebhookAddress!.Address);
        Assert.Equal("no-store", making.Response.Headers.CacheControl.ToString());
        Assert.Empty(making.TempData);

        var again = Controller(host);
        Assert.DoesNotContain(token!, Pages.Everything(again, await again.EditAccount(id)));

        // An exchange without webhooks has no address to make.
        var binance = await host.AddAccountAsync(Store, "binance");
        Assert.IsType<NotFoundResult>(await Controller(host).NewWebhookToken(binance.Id));
    }

    [Fact]
    public async Task The_saved_webhook_secret_can_be_replaced_or_removed()
    {
        await using var host = await TestHost.CreateAsync(database);
        await Controller(host).NewAccount(Input("whitebit", NewKey(host), i => i.WebhookSecret = Secret));
        var id = (await host.Accounts.ListAsync(Store)).Single().Id;
        var saved = (await host.AccountRowAsync(id)).WebhookSecret;

        await Controller(host).EditAccount(id, new AccountFormInput { Label = "Till 1", Enabled = true });
        Assert.Equal(saved, (await host.AccountRowAsync(id)).WebhookSecret);

        await Controller(host).EditAccount(id, new AccountFormInput { Label = "Till 1", Enabled = true, WebhookSecret = "another" });
        Assert.True(host.Secrets.TryUnprotect((await host.AccountRowAsync(id)).WebhookSecret, out var replaced));
        Assert.Equal("another", replaced);

        await Controller(host).EditAccount(id, new AccountFormInput { Label = "Till 1", Enabled = true, RemoveWebhookSecret = true });
        Assert.Null((await host.AccountRowAsync(id)).WebhookSecret);
    }

    [Fact]
    public async Task Refresh_reads_the_assets_again_and_reports_a_failure_in_plain_words()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Till");
        account.Exchange.Offer("USDC", "ethereum", "ETH");

        var controller = Controller(host);
        Pages.Redirect(await controller.RefreshAccount(account.Id), "Accounts");
        Assert.Contains("were read again", Pages.StatusText(controller));
        Assert.Contains((await host.Accounts.GetAsync(Store, account.Id))!.Catalogue, n => n.Asset == "USDC");

        account.Exchange.NetworksError = new HttpRequestException("raw body " + Secret);
        var failing = Controller(host);
        Pages.Redirect(await failing.RefreshAccount(account.Id), "Accounts");
        Assert.Contains("could not be read: The exchange could not be reached.", Pages.StatusText(failing));
        Assert.DoesNotContain(Secret, Pages.StatusText(failing));
    }

    private static void AssertNoSecret(string everything, string apiKey)
    {
        Assert.DoesNotContain(apiKey, everything);
        Assert.DoesNotContain(Secret, everything);
        Assert.DoesNotContain(Passphrase, everything);
    }
}
