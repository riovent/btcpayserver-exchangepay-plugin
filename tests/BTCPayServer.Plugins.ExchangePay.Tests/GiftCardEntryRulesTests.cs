using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.Extensions.DependencyInjection;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// When nothing of a gift card is sent to an exchange: an invoice that takes no card, a store that offers
/// none, an entry no card has, and an account whose wrong tries came close to what the exchange allows.
/// </summary>
public sealed class GiftCardEntryRulesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-rules";
    private const string Code = "WBcode-0001-ABCD";
    private const string Number = "6000100020003000";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly string Schema = ExchangePayConstants.DatabaseSchema;

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    private static async Task NothingWasAskedAsync(TestHost host, TestAccount account)
    {
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(Desk(account).NumbersRead);
        Assert.Empty(await RowsAsync(host));
        Assert.Empty(await host.AllDepositsAsync());
    }

    /// <summary>A code the exchange does not know, entered at the exchange that redeems unseen. Each call is one wrong try.</summary>
    private static async Task<GiftCardAnswer> WrongCodeAsync(TestHost host, int nth)
    {
        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, $"WRONG-CODE-{nth:D4}"));
        host.Advance(Second);
        return answer;
    }

    // ---- The invoice ------------------------------------------------------------------------------

    public static TheoryData<string> ClosedInvoices => ["missing", "archived", "paid", "settled", "expired", "invalid", "other-methods"];

    [Theory]
    [MemberData(nameof(ClosedInvoices))]
    public async Task An_invoice_that_is_not_waiting_for_an_ExchangePay_payment_takes_no_card(string what)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Desk(account).Add(Code, "USDT", 25m);
        host.OpenInvoice(Store, "inv-1");
        switch (what)
        {
            case "missing": host.Invoices.Remove("inv-1"); break;
            case "archived": host.Invoices.Change("inv-1", invoice => invoice with { Archived = true }); break;
            case "paid": host.SetStage("inv-1", InvoiceStage.Paid); break;
            case "settled": host.SetStage("inv-1", InvoiceStage.Settled); break;
            case "expired": host.SetStage("inv-1", InvoiceStage.Expired); break;
            case "invalid": host.SetStage("inv-1", InvoiceStage.Invalid); break;
            default: host.Invoices.Change("inv-1", invoice => invoice with { PaymentMethodIds = ["BTC-CHAIN", "BTC-LN"] }); break;
        }

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.ClosedText), (answer.Outcome, answer.Text.Template));
        await NothingWasAskedAsync(host, account);
    }

    [Fact]
    public async Task An_invoice_that_expires_within_two_minutes_takes_no_card()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Desk(account).Add(Code, "USDT", 25m);
        var invoice = host.OpenInvoice(Store, "inv-1");
        Assert.Equal(TimeSpan.FromMinutes(2), GiftCardPayments.ExpiryMargin);

        // One second less than two minutes are left.
        host.Advance(invoice.ExpiresAt - host.Now - GiftCardPayments.ExpiryMargin + Second);
        var late = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.ExpiresSoonText), (late.Outcome, late.Text.Template));
        await NothingWasAskedAsync(host, account);

        // With two minutes left to the second, the card is taken.
        host.Advance(-Second);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
    }

    // ---- The store's account ----------------------------------------------------------------------

    public static TheoryData<string> AccountsThatTakeNone =>
        ["switched-off", "disabled", "main", "key-refused", "other-store", "other-exchange", "unknown-exchange", "exchange-without-cards"];

    [Theory]
    [MemberData(nameof(AccountsThatTakeNone))]
    public async Task A_store_without_an_account_that_takes_the_card_offers_none(string what)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Desk(account).Add(Code, "USDT", 25m);
        host.OpenInvoice(Store, "inv-1");
        var exchange = Listed;
        switch (what)
        {
            case "switched-off":
                Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { TakeGiftCards = false })).Ok);
                break;
            case "disabled":
                Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Enabled = false })).Ok);
                break;
            // The switch is cleared with the role by the service; here the row says both, and the role decides.
            case "main":
                await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Role\" = 'Main' WHERE \"Id\" = '{account.Id}'");
                break;
            case "key-refused":
                await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"AuthFailedAt\" = now() WHERE \"Id\" = '{account.Id}'");
                break;
            case "other-store":
                await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"StoreId\" = 'store-of-someone-else' WHERE \"Id\" = '{account.Id}'");
                break;
            case "other-exchange": exchange = ReadFirst; break;
            case "unknown-exchange": exchange = "no-such-exchange"; break;
            default:
                // An account of an exchange whose cards this version cannot redeem, with the switch set behind the service's back.
                var other = await host.AddAccountAsync(Store, "okx");
                await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"TakeGiftCards\" = true WHERE \"Id\" = '{other.Id}'");
                exchange = "okx";
                break;
        }

        var answer = await Cards(host).EnterAsync(Entry("inv-1", exchange, Code, Number));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.NotOfferedText), (answer.Outcome, answer.Text.Template));
        await NothingWasAskedAsync(host, account);
    }

    [Fact]
    public async Task Of_two_accounts_that_take_the_card_the_first_in_the_store_s_order_redeems_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await AccountAsync(host, Store, Listed);
        var second = await AccountAsync(host, Store, Listed);
        Desk(first).Add(Code, "USDT", 25m);
        Desk(second).Add(Code, "USDT", 25m);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");

        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        Assert.Single(Desk(first).Requests);
        Assert.Empty(Desk(second).Requests);

        // The store puts the second account first: the next card goes to it.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Priority\" = -1 WHERE \"Id\" = '{second.Id}'");
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-2", Listed, Code))).Outcome);
        Assert.Single(Desk(first).Requests);
        Assert.Single(Desk(second).Requests);
        Assert.Equal([first.AccountKey, second.AccountKey], (await RowsAsync(host)).OrderBy(r => r.InvoiceId).Select(r => r.AccountKey));
    }

    // ---- What was typed ---------------------------------------------------------------------------

    public static TheoryData<string, string?, string?, string> BadEntries => new()
    {
        { new string('A', GiftCardPayments.MaxCodeLength + 1), Number, null, GiftCardPayments.BadEntryText },
        { Code, new string('1', GiftCardPayments.MaxNumberLength + 1), null, GiftCardPayments.BadEntryText },
        { Code, Number, new string('p', GiftCardPayments.MaxPassphraseLength + 1), GiftCardPayments.BadEntryText },
        { "CODE\u0000WITH-NUL", Number, null, GiftCardPayments.BadEntryText },
        { Code, "6000\u00011000", null, GiftCardPayments.BadEntryText },
        { Code, Number, "pass\u001bphrase", GiftCardPayments.BadEntryText },
        { "", Number, null, GiftCardPayments.NeedCodeText },
        { " \t ", Number, null, GiftCardPayments.NeedCodeText },
        { Code, null, null, GiftCardPayments.NeedNumberText },
        { Code, "  ", null, GiftCardPayments.NeedNumberText }
    };

    [Theory]
    [MemberData(nameof(BadEntries))]
    public async Task An_entry_no_card_has_is_turned_down_before_anything_is_asked(string code, string? number, string? passphrase, string text)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, code, number, passphrase));

        Assert.Equal((GiftCardOutcome.Refused, text), (answer.Outcome, answer.Text.Template));
        await NothingWasAskedAsync(host, account);
    }

    [Fact]
    public async Task The_longest_entry_a_card_can_have_is_sent()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        var code = new string('C', GiftCardPayments.MaxCodeLength);
        var number = new string('7', GiftCardPayments.MaxNumberLength);
        Desk(account).Add(code, "USDT", 5m, number: number);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, code, number, new string('p', GiftCardPayments.MaxPassphraseLength),
            confirmAsset: "USDT", confirmAmount: 5m));

        Assert.Equal(GiftCardOutcome.Credited, answer.Outcome);
        Assert.Equal(number, (await RowAsync(host)).Number);
    }

    // ---- The plugin's own limit on wrong tries ----------------------------------------------------

    [Fact]
    public async Task Where_the_exchange_documents_no_limit_five_wrong_codes_in_an_hour_stop_the_sixth()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        Assert.Equal((5, TimeSpan.FromHours(1)), (GiftCardPayments.DefaultTries, GiftCardPayments.DefaultWindow));
        var first = host.Now;

        for (var nth = 1; nth <= 5; nth++)
            Assert.Equal(GiftCardPayments.WrongText, (await WrongCodeAsync(host, nth)).Text.Template);
        // The sixth entry is not sent, wrong or right.
        var sixth = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (sixth.Outcome, sixth.Text.Template));
        Assert.Equal(5, Desk(account).Requests.Count);
        Assert.Equal(5, (await RowsAsync(host)).Count);

        // It stays so until the first of the five is an hour old.
        host.Advance(first + GiftCardPayments.DefaultWindow - host.Now - Second);
        host.OpenInvoice(Store, "inv-1");
        var early = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (early.Outcome, early.Text.Template));
        host.Advance(Second);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        Assert.Equal(6, Desk(account).Requests.Count);
    }

    [Fact]
    public async Task Cards_that_were_redeemed_are_no_wrong_tries()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");

        // Four wrong codes, and six cards that are redeemed between and after them.
        for (var nth = 1; nth <= 6; nth++)
        {
            if (nth <= 4)
                await WrongCodeAsync(host, nth);
            Desk(account).Add($"GOOD-CODE-{nth:D4}", "USDT", 1m);
            Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, $"GOOD-CODE-{nth:D4}"))).Outcome);
            host.Advance(Second);
        }

        Assert.Equal(10, Desk(account).Requests.Count);
        // The fifth wrong code is still sent, and it is the last.
        Assert.Equal(GiftCardPayments.WrongText, (await WrongCodeAsync(host, 5)).Text.Template);
        Assert.Equal(GiftCardPayments.PausedText, (await WrongCodeAsync(host, 6)).Text.Template);
        Assert.Equal(11, Desk(account).Requests.Count);
    }

    [Theory]
    [InlineData(FakeGiftCardDesk.UsedCode, true)]
    [InlineData("something-new", true)]
    [InlineData(null, true)]
    [InlineData(FakeGiftCardDesk.NotAcceptedCode, false)]
    public async Task What_the_exchange_may_count_as_a_wrong_try_counts_here(string? refusal, bool counts)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        // Null stands for an answer that never arrives: nobody knows what the exchange made of the code.
        if (refusal is null)
            Desk(account).RedeemError = new HttpRequestException("The connection was reset.");
        else
            Desk(account).RedeemError = FakeGiftCardDesk.Refusal(ExchangeKind.WhiteBit, refusal);

        for (var nth = 1; nth <= 5; nth++)
            await WrongCodeAsync(host, nth);
        Desk(account).RedeemError = null;
        Desk(account).Add(Code, "USDT", 25m);
        var sixth = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal(counts ? GiftCardOutcome.Unavailable : GiftCardOutcome.Credited, sixth.Outcome);
        Assert.Equal(counts ? 5 : 6, Desk(account).Requests.Count);
    }

    [Fact]
    public async Task The_limit_is_each_account_s_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var other = await AccountAsync(host, "store-rules-2", Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice("store-rules-2", "inv-2");
        Desk(other).Add(Code, "USDT", 25m);
        for (var nth = 1; nth <= 5; nth++)
            await WrongCodeAsync(host, nth);
        Assert.Equal(GiftCardPayments.PausedText, (await WrongCodeAsync(host, 6)).Text.Template);

        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-2", Listed, Code))).Outcome);
        Assert.Equal(5, Desk(account).Requests.Count);
    }

    [Fact]
    public async Task Where_the_exchange_documents_its_limits_the_plugin_stops_two_tries_short_of_each()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        var support = ExchangeRegistry.Find(ReadFirst)!.GiftCards!;
        // The exchange stops redeeming after five wrong codes in a day, and reading after five wrong numbers in an hour.
        Assert.Equal((new GiftCardLockOut(5, TimeSpan.FromHours(24)), new GiftCardLockOut(5, TimeSpan.FromHours(1))), (support.WrongCodes, support.WrongNumbers));
        Assert.Equal(2, GiftCardPayments.TriesKeptBack);
        Desk(account).Add("RIGHT-CODE-0001", "USDT", 10m, number: Number);
        var first = host.Now;

        // Two wrong numbers and two wrong codes: neither count has reached its limit of three.
        for (var nth = 1; nth <= 2; nth++)
        {
            Assert.Equal(GiftCardPayments.WrongText, (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "RIGHT-CODE-0001", $"700000000000000{nth}"))).Text.Template);
            host.Advance(Second);
            Assert.Equal(GiftCardPayments.WrongText,
                (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, $"WRONG-CODE-{nth:D4}", Number, confirmAsset: "USDT", confirmAmount: 10m))).Text.Template);
            host.Advance(Second);
        }
        Assert.Equal([true, false, true, false], (await RowsAsync(host)).Select(r => r.AtCheck));
        // The third wrong number is read, and nothing after it.
        Assert.Equal(GiftCardPayments.WrongText, (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "RIGHT-CODE-0001", "7000000000000003"))).Text.Template);
        host.Advance(Second);
        var reads = Desk(account).NumbersRead.Count;
        var stopped = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "RIGHT-CODE-0001", Number, confirmAsset: "USDT", confirmAmount: 10m));
        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (stopped.Outcome, stopped.Text.Template));
        Assert.Equal(reads, Desk(account).NumbersRead.Count);
        Assert.Equal(2, Desk(account).Requests.Count);

        // An hour after the first wrong number the reads go on, and a third wrong code is sent.
        host.Advance(first + TimeSpan.FromHours(1) - host.Now);
        host.OpenInvoice(Store, "inv-1");
        Assert.Equal(GiftCardPayments.WrongText,
            (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "WRONG-CODE-0003", Number, confirmAsset: "USDT", confirmAmount: 10m))).Text.Template);
        host.Advance(Second);
        Assert.Equal(3, Desk(account).Requests.Count);
        // Three wrong codes in a day: the right code is not sent now, an hour later or twenty hours later.
        foreach (var wait in new[] { TimeSpan.Zero, TimeSpan.FromHours(2), TimeSpan.FromHours(20) })
        {
            host.Advance(wait);
            host.OpenInvoice(Store, "inv-1");
            Assert.Equal(GiftCardPayments.PausedText,
                (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "RIGHT-CODE-0001", Number, confirmAsset: "USDT", confirmAmount: 10m))).Text.Template);
        }
        Assert.Equal(3, Desk(account).Requests.Count);
        // A day after the first wrong code it is.
        host.Advance(first + TimeSpan.FromHours(24) + 2 * Second - host.Now);
        host.OpenInvoice(Store, "inv-1");
        Assert.Equal(GiftCardOutcome.Credited,
            (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, "RIGHT-CODE-0001", Number, confirmAsset: "USDT", confirmAmount: 10m))).Outcome);
    }

    [Fact]
    public async Task Wrong_codes_count_for_as_long_as_the_window_of_codes_even_where_the_window_of_numbers_is_longer()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        // No exchange of this version documents a longer window for numbers than for codes. One that did:
        var support = ExchangeRegistry.Find(ReadFirst)!.GiftCards! with
        {
            WrongCodes = new GiftCardLockOut(5, TimeSpan.FromHours(1)),
            WrongNumbers = new GiftCardLockOut(5, TimeSpan.FromHours(24))
        };
        for (var nth = 1; nth <= 3; nth++)
            Assert.Equal(GiftCardPayments.WrongText, (await WrongCodeAsync(host, nth)).Text.Template);
        var third = host.Now - Second;
        await using var db = host.Database.CreateContext();

        // Three wrong codes within the hour stop the account, two tries short of the five.
        Assert.True(await GiftCardPayments.PausedAsync(db, account.AccountKey, support, host.Now, CancellationToken.None));
        Assert.True(await GiftCardPayments.PausedAsync(db, account.AccountKey, support, third + TimeSpan.FromHours(1) - 3 * Second, CancellationToken.None));
        // An hour after the first of them they are two. The rows are read a day back, for the numbers' sake,
        // and count as wrong codes no longer.
        Assert.False(await GiftCardPayments.PausedAsync(db, account.AccountKey, support, third + TimeSpan.FromHours(1) - Second, CancellationToken.None));
        Assert.False(await GiftCardPayments.PausedAsync(db, account.AccountKey, support, third + TimeSpan.FromHours(20), CancellationToken.None));
    }

    // ---- What the exchange says stops everything --------------------------------------------------

    [Fact]
    public async Task After_the_exchange_says_it_stopped_redeeming_nothing_is_sent_for_as_long_as_its_stop_lasts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).RedeemError = FakeGiftCardDesk.Refusal(ExchangeKind.WhiteBit, FakeGiftCardDesk.LockedCode);
        var told = await Cards(host).EnterAsync(Entry("inv-1", Listed, "SOME-OTHER-CODE"));
        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (told.Outcome, told.Text.Template));
        Desk(account).RedeemError = null;

        // One second before the hour is over nothing is sent; when it is over, the card is redeemed.
        host.Advance(GiftCardPayments.DefaultWindow - Second);
        host.OpenInvoice(Store, "inv-1");
        Assert.Equal(GiftCardPayments.PausedText, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Text.Template);
        Assert.Single(Desk(account).Requests);
        host.Advance(Second);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 24)]
    public async Task A_stop_the_exchange_documents_lasts_as_long_as_it_documents_for_reads_and_for_codes(bool atRead, int hours)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m, number: Number);
        var locked = FakeGiftCardDesk.Refusal(ExchangeKind.Binance, FakeGiftCardDesk.LockedCode);
        if (atRead)
            Desk(account).CheckError = locked;
        else
            Desk(account).RedeemError = locked;
        var told = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 25m));
        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (told.Outcome, told.Text.Template));
        Assert.Equal((GiftCardRefusal.LockedOut, atRead), ((await RowAsync(host)).Refusal, (await RowAsync(host)).AtCheck));
        Desk(account).CheckError = null;
        Desk(account).RedeemError = null;
        var reads = Desk(account).NumbersRead.Count;

        host.Advance(TimeSpan.FromHours(hours) - Second);
        host.OpenInvoice(Store, "inv-1");
        Assert.Equal(GiftCardPayments.PausedText,
            (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 25m))).Text.Template);
        Assert.Equal(reads, Desk(account).NumbersRead.Count);
        host.Advance(Second);
        Assert.Equal(GiftCardOutcome.Credited,
            (await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 25m))).Outcome);
    }

    [Theory]
    [InlineData(FakeGiftCardDesk.AccountCode)]
    [InlineData(FakeGiftCardDesk.KeyCode)]
    public async Task After_the_exchange_says_the_account_or_its_key_cannot_redeem_nothing_is_sent_for_ten_minutes(string refusal)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).RedeemError = FakeGiftCardDesk.Refusal(ExchangeKind.WhiteBit, refusal);
        Assert.Equal(GiftCardPayments.PausedText, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Text.Template);
        Desk(account).RedeemError = null;
        Assert.Equal(TimeSpan.FromMinutes(10), GiftCardPayments.FaultPause);

        host.Advance(GiftCardPayments.FaultPause - Second);
        Assert.Equal(GiftCardPayments.PausedText, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Text.Template);
        Assert.Single(Desk(account).Requests);
        // The code was turned down, not redeemed, so the same code can be entered again.
        host.Advance(Second);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
    }

    [Fact]
    public async Task An_account_whose_key_cannot_be_read_on_this_server_sends_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        // The key was protected by another server's keys.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Credentials\" = 'not-readable-here' WHERE \"Id\" = '{account.Id}'");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.PausedText), (answer.Outcome, answer.Text.Template));
        await NothingWasAskedAsync(host, account);
    }

    // ---- One entry at a time ----------------------------------------------------------------------

    [Fact]
    public async Task An_entry_that_cannot_get_its_turn_in_time_is_not_sent()
    {
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(new ShortWaits(clock));
        });
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).Add("WBcode-0002-EFGH", "USDT", 5m);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Desk(account).BeforeRedeem = async _ =>
        {
            arrived.TrySetResult();
            await release.Task;
        };

        var first = Task.Run(() => Cards(host).EnterAsync(Entry("inv-1", Listed, Code)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The exchange takes its time with the first card: the second entry gives up waiting for its turn.
        var second = await Cards(host).EnterAsync(Entry("inv-2", Listed, "WBcode-0002-EFGH"));
        release.SetResult();

        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.BusyText), (second.Outcome, second.Text.Template));
        Assert.Equal(GiftCardOutcome.Credited, (await first).Outcome);
        Assert.Equal(Code, Assert.Single(Desk(account).Requests).Code);
        Assert.Single(await RowsAsync(host));
        Assert.Equal(TimeSpan.FromSeconds(20), GiftCardPayments.TurnLimit);
    }
}
