using System.Net;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class AccountServiceTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    [Fact]
    public async Task Adding_an_account_stores_it_with_its_catalogue_and_without_readable_secrets()
    {
        await using var host = await TestHost.CreateAsync(database);
        var fake = new FakeExchange { Uid = "4711" }
            .Offer("USDT", "tron", "TRX", minDeposit: 1m)
            .Offer("USDT", "ethereum", "ETH")
            // Not an asset of this server: of no use at checkout.
            .Offer("NOTLISTED", "ethereum", "ETH");
        host.Exchanges.Register("live-key-123456", fake);

        var result = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = "Binance",
            Label = "  Main shop  ",
            ApiKey = " live-key-123456 ",
            ApiSecret = "very-secret-value"
        });

        Assert.True(result.Ok);
        var account = result.Account!;
        Assert.Equal("binance", account.Exchange);
        Assert.Equal("Binance", account.ExchangeName);
        Assert.Equal("Main shop", account.Label);
        Assert.Equal("4711", account.AccountUid);
        Assert.Equal("binance:4711", account.AccountKey);
        Assert.Equal("live***", account.ApiKeyHint);
        Assert.False(account.HasPassphrase);
        Assert.True(account.Enabled);
        Assert.Equal(AccountRole.Receive, account.Role);
        Assert.Equal(0, account.Priority);
        Assert.Equal(host.Now, account.CreatedAt);
        Assert.Equal(host.Now, account.CatalogueAt);
        Assert.Equal(["USDT", "USDT"], account.Catalogue.Select(n => n.Asset).ToArray());
        Assert.Equal(1m, account.Catalogue.Single(n => n.NetworkId == "tron").MinDeposit);

        var row = await host.AccountRowAsync(account.Id);
        Assert.DoesNotContain("very-secret-value", row.Credentials);
        Assert.DoesNotContain("live-key-123456", row.Credentials);
        Assert.True(host.Secrets.TryUnprotectCredentials(row.Credentials, out var credentials));
        Assert.Equal("live-key-123456", credentials.ApiKey);
        Assert.Equal("very-secret-value", credentials.ApiSecret);
    }

    [Fact]
    public async Task Accounts_are_listed_in_the_order_they_were_added()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, label: "first");
        var second = await host.AddAccountAsync(Store, "okx", label: "second");
        await host.AddAccountAsync("another-store", label: "elsewhere");

        var listed = await host.Accounts.ListAsync(Store);

        Assert.Equal([first.Id, second.Id], listed.Select(a => a.Id).ToArray());
        Assert.Equal([0, 1], listed.Select(a => a.Priority).ToArray());
        Assert.True(listed[1].HasPassphrase);
        Assert.Null(await host.Accounts.GetAsync("another-store", first.Id));
    }

    [Fact]
    public async Task An_account_without_an_id_from_the_exchange_is_keyed_by_a_fingerprint_of_the_api_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("anon-key-000001", new FakeExchange { Uid = null }.Offer("USDT", "tron"));

        var result = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = "bitstamp",
            ApiKey = "anon-key-000001",
            ApiSecret = "s3cret-s3cret"
        });

        Assert.True(result.Ok);
        Assert.Null(result.Account!.AccountUid);
        Assert.Equal(AccountService.DeriveAccountKey("bitstamp", null, "anon-key-000001"), result.Account.AccountKey);
        Assert.Matches("^bitstamp:k[0-9a-f]{16}$", result.Account.AccountKey);
        Assert.DoesNotContain("anon-key", result.Account.AccountKey);
    }

    [Fact]
    public async Task The_same_exchange_account_has_the_same_key_in_every_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var one = await host.AddAccountAsync("store-1", uid: "shared");
        var two = await host.AddAccountAsync("store-2", uid: "shared");

        Assert.NotEqual(one.Id, two.Id);
        Assert.Equal(one.AccountKey, two.AccountKey);
    }

    [Theory]
    [InlineData("nowhere", "Unknown exchange.")]
    [InlineData("", "Unknown exchange.")]
    public async Task An_unknown_exchange_is_refused(string exchange, string error)
    {
        await using var host = await TestHost.CreateAsync(database);
        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = exchange, ApiKey = "k", ApiSecret = "s" });

        Assert.False(result.Ok);
        Assert.Equal([error], result.Errors);
        Assert.Empty(await host.Accounts.ListAsync(Store));
    }

    [Fact]
    public async Task Missing_credentials_are_named_before_the_exchange_is_asked()
    {
        await using var host = await TestHost.CreateAsync(database);
        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = "okx", ApiKey = " ", ApiSecret = "" });

        Assert.False(result.Ok);
        Assert.Equal(
            ["The API key is missing.", "The API secret is missing.", "OKX needs the passphrase of the API key."],
            result.Errors);
        Assert.Empty(host.Exchanges.Created);
    }

    [Fact]
    public async Task An_unknown_region_and_a_long_label_are_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        var region = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = "binance", Region = "moon", ApiKey = "key-abcdefgh", ApiSecret = "secret"
        });
        var label = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = "binance", Label = new string('x', AccountService.MaxLabelLength + 1), ApiKey = "key-abcdefgh", ApiSecret = "secret"
        });

        Assert.Equal(["Unknown region for Binance."], region.Errors);
        Assert.Equal(["The label can have at most 64 characters."], label.Errors);
    }

    [Fact]
    public async Task A_key_the_exchange_rejects_is_not_saved_and_the_error_holds_no_secret()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("leaky-key-1234", new FakeExchange
        {
            AccountError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2014",
                "Signature for leaky-key-1234 with top-secret-123 was wrong")
        });

        var result = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = "binance", ApiKey = "leaky-key-1234", ApiSecret = "top-secret-123"
        });

        Assert.False(result.Ok);
        var error = Assert.Single(result.Errors);
        Assert.DoesNotContain("top-secret-123", error);
        Assert.DoesNotContain("leaky-key-1234", error);
        Assert.Contains("***", error);
        Assert.Empty(await host.Accounts.ListAsync(Store));
    }

    [Fact]
    public async Task A_key_that_can_withdraw_from_anywhere_is_refused()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("withdraw-key-01", new FakeExchange
        {
            Uid = "1",
            Permissions = new KeyPermissionReport { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = false }
        });

        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = "binance", ApiKey = "withdraw-key-01", ApiSecret = "secret" });

        Assert.False(result.Ok);
        Assert.Contains("can withdraw and is not restricted to an IP address", Assert.Single(result.Errors));
    }

    [Fact]
    public async Task A_key_that_can_trade_is_saved_with_a_warning()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("trading-key-001", new FakeExchange
        {
            Uid = "2",
            Permissions = new KeyPermissionReport { CanRead = true, CanTrade = true, CanWithdraw = false }
        }.Offer("USDT", "tron"));

        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = "binance", ApiKey = "trading-key-001", ApiSecret = "secret" });

        Assert.True(result.Ok);
        Assert.Equal(["This key can trade. A key that can't trade is safer."], result.Warnings);
    }

    [Fact]
    public async Task An_account_is_saved_even_when_its_catalogue_cannot_be_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("flaky-key-00001", new FakeExchange
        {
            Uid = "3",
            NetworksError = new HttpRequestException("connection refused")
        });

        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = "binance", ApiKey = "flaky-key-00001", ApiSecret = "secret" });

        Assert.True(result.Ok);
        Assert.Contains("could not be read: The exchange could not be reached.", Assert.Single(result.Warnings));
        Assert.Empty(result.Account!.Catalogue);
        // The note on the account says what it was that failed.
        Assert.Equal("Its assets and networks could not be read: The exchange could not be reached.", result.Account.LastError);
        Assert.Null(result.Account.AuthFailedAt);
    }

    [Fact]
    public async Task Refreshing_the_catalogue_picks_up_what_the_exchange_offers_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.Offer("USDC", "base", "BASE");
        host.Advance(TimeSpan.FromMinutes(5));

        var error = await host.Accounts.RefreshCatalogueAsync(Store, account.Id);

        Assert.Null(error);
        var view = await host.Accounts.GetAsync(Store, account.Id);
        Assert.Contains(view!.Catalogue, n => n is { Asset: "USDC", NetworkId: "base" });
        Assert.Equal(host.Now, view.CatalogueAt);
        Assert.Equal("The account was not found.", await host.Accounts.RefreshCatalogueAsync("other", account.Id));
    }

    [Fact]
    public async Task A_rejected_key_during_a_catalogue_refresh_marks_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.NetworksError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");

        var error = await host.Accounts.RefreshCatalogueAsync(Store, account.Id);

        Assert.Contains("Invalid API-key.", error);
        var view = await host.Accounts.GetAsync(Store, account.Id);
        Assert.Equal(host.Now, view!.AuthFailedAt);
        // What was known about the account is kept.
        Assert.NotEmpty(view.Catalogue);
    }

    [Fact]
    public async Task Changing_label_role_and_state_asks_the_exchange_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var calls = account.Exchange.AccountCalls;

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "Renamed", Enabled = false, Role = AccountRole.Main });

        Assert.True(result.Ok);
        Assert.Equal("Renamed", result.Account!.Label);
        Assert.False(result.Account.Enabled);
        Assert.Equal(AccountRole.Main, result.Account.Role);
        Assert.Equal(calls, account.Exchange.AccountCalls);
    }

    [Fact]
    public async Task A_new_key_of_the_same_exchange_account_replaces_the_old_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "same");
        host.Exchanges.Register("rotated-key-0001", new FakeExchange { Uid = "same" }.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        await using (var db = database.CreateContext())
        {
            await db.Accounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.AuthFailedAt, host.Now)
                .SetProperty(a => a.LastError, "Invalid API-key."));
        }

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "rotated-key-0001", ApiSecret = "new-secret" });

        Assert.True(result.Ok);
        Assert.Equal("rota***", result.Account!.ApiKeyHint);
        Assert.Equal(account.AccountKey, result.Account.AccountKey);
        Assert.Null(result.Account.AuthFailedAt);
        Assert.Null(result.Account.LastError);
        Assert.Contains(result.Account.Catalogue, n => n.Asset == "USDC");
    }

    [Fact]
    public async Task A_key_of_another_exchange_account_is_refused_on_update()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "mine");
        host.Exchanges.Register("foreign-key-0001", new FakeExchange { Uid = "someone-else" });

        var result = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ApiKey = "foreign-key-0001", ApiSecret = "secret" });

        Assert.False(result.Ok);
        Assert.Equal(["This key belongs to a different exchange account. Connect it as a new account instead."], result.Errors);
        var row = await host.AccountRowAsync(account.Id);
        Assert.True(host.Secrets.TryUnprotectCredentials(row.Credentials, out var credentials));
        Assert.Equal(account.ApiKey, credentials.ApiKey);
    }

    [Fact]
    public async Task Updating_an_unknown_account_or_one_of_another_store_fails()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        Assert.Equal(["The account was not found."], (await host.Accounts.UpdateAsync(Store, "missing", new AccountUpdate { Label = "x" })).Errors);
        Assert.Equal(["The account was not found."], (await host.Accounts.UpdateAsync("other-store", account.Id, new AccountUpdate { Label = "x" })).Errors);
        Assert.Equal(["The account was not found."], (await host.Accounts.DeleteAsync("other-store", account.Id)).Errors);
    }

    [Fact]
    public async Task An_account_an_invoice_is_waiting_on_cannot_be_deleted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");

        var refused = await host.Accounts.DeleteAsync(Store, account.Id);
        Assert.False(refused.Ok);
        Assert.Contains("An invoice still holds this account.", Assert.Single(refused.Errors));

        await host.Reservations.ReleaseAsync(reservation.Id);
        var deleted = await host.Accounts.DeleteAsync(Store, account.Id);

        Assert.True(deleted.Ok);
        Assert.Empty(await host.Accounts.ListAsync(Store));
        await using var db = database.CreateContext();
        Assert.Equal(0, await db.AddressCache.CountAsync());
        // The reservation stays on record: a late payment is still told apart from a stranger's.
        Assert.Equal(1, await db.Reservations.CountAsync());
    }

    [Fact]
    public async Task Reordering_puts_the_named_accounts_first_and_keeps_the_rest_in_order()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store, label: "a");
        var b = await host.AddAccountAsync(Store, label: "b");
        var c = await host.AddAccountAsync(Store, label: "c");

        await host.Accounts.ReorderAsync(Store, [c.Id, "unknown", c.Id]);

        var listed = await host.Accounts.ListAsync(Store);
        Assert.Equal([c.Id, a.Id, b.Id], listed.Select(x => x.Id).ToArray());
        Assert.Equal([0, 1, 2], listed.Select(x => x.Priority).ToArray());
    }

    [Fact]
    public async Task Only_an_exchange_with_webhooks_gets_a_webhook_token()
    {
        await using var host = await TestHost.CreateAsync(database);
        var binance = await host.AddAccountAsync(Store);
        var whitebit = await host.AddAccountAsync(Store, "whitebit");

        Assert.False(binance.View.HasWebhook);
        Assert.Null(await host.Accounts.GetWebhookTokenAsync(Store, binance.Id));
        Assert.Null(await host.Accounts.RegenerateWebhookTokenAsync(Store, binance.Id));

        Assert.True(whitebit.View.HasWebhook);
        var token = await host.Accounts.GetWebhookTokenAsync(Store, whitebit.Id);
        Assert.NotNull(token);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        // Stored protected: the row is of no use to someone who only reads the database.
        Assert.DoesNotContain(token, (await host.AccountRowAsync(whitebit.Id)).WebhookToken);
        Assert.Null(await host.Accounts.GetWebhookTokenAsync("other-store", whitebit.Id));

        var renewed = await host.Accounts.RegenerateWebhookTokenAsync(Store, whitebit.Id);
        Assert.NotNull(renewed);
        Assert.NotEqual(token, renewed);
        Assert.Equal(renewed, await host.Accounts.GetWebhookTokenAsync(Store, whitebit.Id));
    }

    [Fact]
    public async Task A_webhook_secret_can_be_set_and_cleared()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "whitebit");
        Assert.False(account.View.HasWebhookSecret);

        var set = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { WebhookSecret = " hook-secret " });
        Assert.True(set.Account!.HasWebhookSecret);
        var row = await host.AccountRowAsync(account.Id);
        Assert.True(host.Secrets.TryUnprotect(row.WebhookSecret, out var secret));
        Assert.Equal("hook-secret", secret);

        var cleared = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { ClearWebhookSecret = true });
        Assert.False(cleared.Account!.HasWebhookSecret);
    }

    [Fact]
    public async Task A_store_cannot_connect_more_accounts_than_the_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        await using (var db = database.CreateContext())
        {
            for (var i = 0; i < AccountService.MaxAccountsPerStore; i++)
            {
                db.Accounts.Add(new AccountData
                {
                    Id = "bulk" + i,
                    StoreId = Store,
                    Exchange = "binance",
                    Label = "bulk",
                    Credentials = "x",
                    AccountKey = "binance:bulk" + i,
                    Priority = i,
                    CreatedAt = host.Now
                });
            }
            await db.SaveChangesAsync();
        }
        host.Exchanges.Register("one-too-many-key", new FakeExchange { Uid = "extra" });

        var result = await host.Accounts.AddAsync(Store, new AccountInput { Exchange = "binance", ApiKey = "one-too-many-key", ApiSecret = "secret" });

        Assert.Equal(["A store can have at most 50 exchange accounts."], result.Errors);
    }

    [Fact]
    public async Task Changes_are_announced_per_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var changed = new List<string>();
        host.Accounts.Changed += changed.Add;

        var account = await host.AddAccountAsync(Store);
        await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "x" });
        await host.Accounts.DeleteAsync(Store, account.Id);

        Assert.Equal([Store, Store, Store], changed);
    }

    [Fact]
    public void Text_forms_of_inputs_never_show_what_was_typed()
    {
        var input = new AccountInput { Exchange = "okx", Label = "Shop", ApiKey = "the-key-value", ApiSecret = "the-secret", Passphrase = "the-phrase", WebhookSecret = "hook" };
        var update = new AccountUpdate { Label = "Shop", ApiKey = "the-key-value", ApiSecret = "the-secret", Passphrase = "the-phrase", WebhookSecret = "hook" };

        foreach (var text in new[] { input.ToString(), update.ToString(), new ExchangeCredentials("the-key-value", "the-secret", "the-phrase").ToString() })
        {
            Assert.DoesNotContain("the-secret", text);
            Assert.DoesNotContain("the-phrase", text);
            Assert.DoesNotContain("the-key-value", text);
            Assert.DoesNotContain("hook", text);
        }
    }

    [Theory]
    [InlineData("abcdefghij", "abcd***")]
    [InlineData("abcdefg", "abcd***")]
    [InlineData("abcdef", "***")]
    [InlineData("", "***")]
    public void A_key_is_shown_as_its_first_characters_only(string key, string expected) =>
        Assert.Equal(expected, AccountService.MaskKey(key));

    [Fact]
    public void A_catalogue_survives_being_stored_as_json()
    {
        AssetNetwork[] networks =
        [
            new() { Asset = "USDT", Chain = "TRX", NetworkId = "tron", ChainName = "Tron (TRC20)", MinDeposit = 0.01m, MemoRequired = false, Confirmations = 20 },
            new() { Asset = "TON", ExchangeAsset = "TONCOIN", Chain = "TON", NetworkId = "ton", DepositEnabled = false, MemoRequired = true, WithdrawFee = 0.1m }
        ];

        var parsed = AccountService.ParseCatalogue(AccountService.SerializeCatalogue(networks));

        Assert.Equal(networks, parsed);
        Assert.Empty(AccountService.ParseCatalogue(null));
        Assert.Empty(AccountService.ParseCatalogue("  "));
        Assert.Empty(AccountService.ParseCatalogue("{ not json"));
    }
    [Theory]
    [InlineData("okx", "4711", "okx:4711", "okx:4711")]
    [InlineData("kraken", null, "kraken:k0123456789abcdef", "kraken:*")]
    [InlineData("kraken", " ", "kraken:k0123456789abcdef", "kraken:*")]
    public void The_hold_key_is_the_account_key_only_when_the_exchange_reported_an_account_id(string exchange, string? uid,
        string accountKey, string expected)
    {
        Assert.Equal(expected, AccountService.HoldKey(exchange, uid, accountKey));
    }

    [Fact]
    public async Task Accounts_with_an_account_id_from_the_exchange_hold_per_exchange_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync(Store, uid: "111");
        var sameElsewhere = await host.AddAccountAsync("store-b", uid: "111");
        var other = await host.AddAccountAsync(Store, uid: "222");

        Assert.Equal("binance:111", AccountService.HoldKey(await host.AccountRowAsync(first.Id)));
        Assert.Equal("binance:111", AccountService.HoldKey(await host.AccountRowAsync(sameElsewhere.Id)));
        Assert.Equal("binance:222", AccountService.HoldKey(await host.AccountRowAsync(other.Id)));
    }

    [Fact]
    public async Task Accounts_without_an_account_id_share_one_hold_key_per_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var one = await host.AddAccountWithoutIdAsync(Store);
        var two = await host.AddAccountWithoutIdAsync("store-b");
        var elsewhere = await host.AddAccountWithoutIdAsync(Store, "okx");

        // Two keys, two account keys, and nothing says whether they are one exchange account.
        Assert.NotEqual(one.AccountKey, two.AccountKey);
        Assert.Equal("bitstamp:*", AccountService.HoldKey(await host.AccountRowAsync(one.Id)));
        Assert.Equal("bitstamp:*", AccountService.HoldKey(await host.AccountRowAsync(two.Id)));
        Assert.Equal("okx:*", AccountService.HoldKey(await host.AccountRowAsync(elsewhere.Id)));
    }
}
