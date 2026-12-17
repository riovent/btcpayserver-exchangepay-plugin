using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using Microsoft.Extensions.Logging;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The money of a gift card beside the account's other money. A deposit that may be the card's money once
/// more is not credited by the rules. The settlement ledger counts a card only where the exchange credits
/// it with the deposits. And a balance read over a card whose amount nobody can add up proves nothing.
/// </summary>
public sealed class GiftCardBesideDepositsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-beside";
    private const string Code = "WBcode-0003-ABCD";
    private const string Number = "6000100020003001";
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);
    private static readonly string Schema = ExchangePayConstants.DatabaseSchema;

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    /// <summary>A card of the exchange, entered for an invoice that takes USDT.</summary>
    private static async Task<GiftCardAnswer> EnterAsync(TestHost host, TestAccount account, string exchange, string invoiceId = "inv-card",
        string asset = "USDT", decimal amount = 25m)
    {
        host.OpenInvoice(Store, invoiceId);
        Desk(account).Add(Code, asset, amount, number: Number);
        return await Cards(host).EnterAsync(Entry(invoiceId, exchange, Code, Number, confirmAsset: asset, confirmAmount: amount));
    }

    /// <summary>An entry whose answer never arrives, so that nobody knows whether the code was redeemed.</summary>
    private static async Task<GiftCardRedemptionData> EnterWithoutAnswerAsync(TestHost host, TestAccount account, string exchange)
    {
        Desk(account).RedeemError = new HttpRequestException("The connection was reset.");
        Assert.Equal(GiftCardOutcome.Unknown, (await EnterAsync(host, account, exchange)).Outcome);
        Desk(account).RedeemError = null;
        return await RowAsync(host);
    }

    /// <summary>One read of the account's deposits that returns these.</summary>
    private static async Task<ProcessSummary> ReadAsync(TestHost host, TestAccount account, params DepositRecord[] records) =>
        await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], records, host.Now);

    private static bool SaysItWaits(LogLine line) =>
        line.Level == LogLevel.Warning && line.Everything.Contains("was not credited to any invoice", StringComparison.Ordinal) &&
        line.Everything.Contains("A gift card was redeemed into this account for invoice inv-card", StringComparison.Ordinal);

    // ---- A deposit that may be the card's money once more -----------------------------------------

    [Theory]
    [InlineData(Listed)]
    [InlineData(ReadFirst)]
    public async Task A_deposit_with_the_asset_and_amount_of_a_card_redeemed_at_about_its_time_waits_for_a_person(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        // Another invoice waits for a payment at the same account, and would take the deposit by the rules.
        await host.ReserveAsync(Store, "inv-chain");
        host.Advance(Step);
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, exchange)).Outcome);
        host.Advance(Step);
        var record = host.Deposit("d-1", 25m);

        var summary = await ReadAsync(host, account, record);

        Assert.Equal((1, 0), (summary.NewDeposits, summary.Attributed));
        var deposit = await host.DepositAsync("d-1");
        Assert.Null(deposit.InvoiceId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal(DepositService.BesideGiftCardReason("inv-card"), deposit.Reason);
        Assert.Contains("inv-card", deposit.Reason, StringComparison.Ordinal);
        Assert.Equal("inv-card", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Single(host.Logs.Of<DepositService>(), SaysItWaits);

        // The next read finds the same, leaves it alone and does not say it again.
        host.Advance(Step);
        summary = await ReadAsync(host, account, record);

        Assert.Equal(0, summary.Attributed);
        Assert.Null((await host.DepositAsync("d-1")).InvoiceId);
        Assert.Single(host.Payments.Added);
        Assert.Single(host.Logs.Of<DepositService>(), SaysItWaits);

        // A person who sees at the exchange that it is a payment of its own gives it to its invoice.
        var decided = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-chain");
        Assert.True(decided.Ok, decided.Error);
        Assert.Equal("inv-chain", (await host.DepositAsync("d-1")).InvoiceId);
        Assert.Equal(["inv-card", "inv-chain"], host.Payments.Added.Select(p => p.InvoiceId));
    }

    [Theory]
    [InlineData(-120, 25, true)]
    [InlineData(-121, 25, false)]
    [InlineData(600, 25, true)]
    [InlineData(601, 25, false)]
    [InlineData(0, 24.99, false)]
    [InlineData(0, 25.01, false)]
    public async Task Only_a_deposit_of_the_card_s_amount_from_two_minutes_before_its_code_was_sent_to_ten_minutes_after_waits(
        int secondsAfterTheSend, double amount, bool waits)
    {
        Assert.Equal((TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)), (DepositService.GiftCardSentAfter, DepositService.GiftCardSentBefore));
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await host.ReserveAsync(Store, "inv-chain");
        host.Advance(TimeSpan.FromMinutes(3));
        var sentAt = host.Now;
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, Listed)).Outcome);
        host.Advance(TimeSpan.FromSeconds(Math.Max(0, secondsAfterTheSend)) + Step);

        var summary = await ReadAsync(host, account, host.Deposit("d-1", (decimal)amount, timestamp: sentAt.AddSeconds(secondsAfterTheSend)));

        var deposit = await host.DepositAsync("d-1");
        Assert.Equal(waits ? 0 : 1, summary.Attributed);
        Assert.Equal(waits ? null : "inv-chain", deposit.InvoiceId);
        if (waits)
            Assert.Equal(DepositService.BesideGiftCardReason("inv-card"), deposit.Reason);
        else
            Assert.NotEqual(AttributionKind.Unmatched, deposit.Attribution);
    }

    [Fact]
    public async Task A_deposit_in_another_asset_than_the_card_s_is_credited_by_the_rules()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await host.ReserveAsync(Store, "inv-chain");
        host.Advance(Step);
        // The card holds an asset its invoice does not take: it was redeemed, and the store holds the money.
        Assert.Equal(GiftCardOutcome.Kept, (await EnterAsync(host, account, Listed, asset: "BTC")).Outcome);
        var card = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Redeemed, card.State);
        Assert.Equal("BTC", card.Asset);
        Assert.Equal(25m, card.Amount);
        host.Advance(Step);

        var summary = await ReadAsync(host, account, host.Deposit("d-1", 25m));

        Assert.Equal(1, summary.Attributed);
        Assert.Equal("inv-chain", (await host.DepositAsync("d-1")).InvoiceId);
    }

    [Fact]
    public async Task While_nobody_knows_what_a_sent_code_held_every_deposit_at_about_its_time_waits_until_the_code_is_found_not_redeemed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await host.ReserveAsync(Store, "inv-chain");
        host.Advance(Step);
        var open = await EnterWithoutAnswerAsync(host, account, Listed);
        Assert.Equal(GiftCardRedemptionState.Unknown, open.State);
        Assert.Null(open.Asset);
        Assert.Null(open.Amount);
        host.Advance(Step);
        // Any amount: what the card held is not known.
        var record = host.Deposit("d-1", 7m);

        var summary = await ReadAsync(host, account, record);

        Assert.Equal(0, summary.Attributed);
        Assert.Equal(DepositService.BesideGiftCardReason("inv-card"), (await host.DepositAsync("d-1")).Reason);
        Assert.Empty(host.Payments.Added);

        // The exchange's list never has the code. Five minutes after the send it counts as not redeemed,
        // and the next read credits by the rules what the card held back.
        host.Advance(GiftCardPayments.AbsenceWait);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, (await RowAsync(host)).State);
        summary = await ReadAsync(host, account, record);

        Assert.Equal(1, summary.Attributed);
        var deposit = await host.DepositAsync("d-1");
        Assert.Equal(("inv-chain", 7m), (deposit.InvoiceId, deposit.Amount));
        Assert.NotEqual(DepositService.BesideGiftCardReason("inv-card"), deposit.Reason);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-chain", 7m), (payment.InvoiceId, payment.Amount));
    }

    [Fact]
    public async Task A_code_the_exchange_turned_down_holds_no_deposit_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await host.ReserveAsync(Store, "inv-chain");
        host.Advance(Step);
        host.OpenInvoice(Store, "inv-card");
        Assert.Equal(GiftCardOutcome.Refused, (await Cards(host).EnterAsync(Entry("inv-card", Listed, "NO-SUCH-CODE-0001"))).Outcome);
        Assert.Equal(GiftCardRedemptionState.Refused, (await RowAsync(host)).State);
        host.Advance(Step);

        var summary = await ReadAsync(host, account, host.Deposit("d-1", 25m));

        Assert.Equal(1, summary.Attributed);
        Assert.Equal("inv-chain", (await host.DepositAsync("d-1")).InvoiceId);
    }

    [Fact]
    public async Task A_card_redeemed_at_another_account_holds_no_deposit_of_this_one_back()
    {
        await using var host = await TestHost.CreateAsync(database);
        var withCards = await AccountAsync(host, Store, Listed);
        var other = await host.AddAccountAsync("store-beside-2", ReadFirst, uid: "9002");
        await host.ReserveAsync("store-beside-2", "inv-chain");
        host.Advance(Step);
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, withCards, Listed)).Outcome);
        host.Advance(Step);

        var summary = await ReadAsync(host, other, host.Deposit("d-1", 25m));

        Assert.Equal(1, summary.Attributed);
        Assert.Equal("inv-chain", (await host.DepositAsync("d-1")).InvoiceId);
    }

    [Fact]
    public async Task A_deposit_the_exchange_returns_under_the_id_of_a_card_s_money_is_left_out_and_changes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, Listed)).Outcome);
        var card = Assert.Single(await host.AllDepositsAsync());
        Assert.StartsWith(DepositService.GiftCardIdPrefix, card.DepositId, StringComparison.Ordinal);
        host.Advance(Step);

        // The same id with another amount and state: stored, it would rewrite what the card paid.
        var summary = await ReadAsync(host, account, host.Deposit(card.DepositId, 9999m, state: DepositState.Failed));

        Assert.Equal(ProcessSummary.Empty, summary);
        var after = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal((card.Amount, card.State, card.InvoiceId, card.PaymentId), (after.Amount, after.State, after.InvoiceId, after.PaymentId));
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        Assert.Single(host.Logs.Of<DepositService>(), l =>
            l.Level == LogLevel.Warning && l.Everything.Contains("begins like the ids this plugin gives the money of a redeemed gift card", StringComparison.Ordinal));
        Assert.False(DepositService.IsUsableId(DepositService.GiftCardIdPrefix));
        Assert.False(DepositService.IsUsableId(DepositService.GiftCardIdPrefix + "0123"));
        // Only the beginning counts, to the letter.
        Assert.True(DepositService.IsUsableId("gift-card"));
        Assert.True(DepositService.IsUsableId("Gift-Card:0123"));
        Assert.True(DepositService.IsUsableId("x" + DepositService.GiftCardIdPrefix));
    }

    // ---- The settlement ledger --------------------------------------------------------------------

    [Theory]
    [InlineData(Listed, true)]
    [InlineData(ReadFirst, false)]
    public async Task A_card_s_money_is_counted_for_settlement_only_where_the_exchange_credits_it_with_the_deposits(string exchange, bool counted)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        var ledger = host.Get<SettlementLedger>();
        Assert.Empty(await ledger.SaveSettingsAsync(Store, new SettlementSettings { Enabled = true }, "user-1"));
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(counted, ExchangeRegistry.Find(exchange)!.GiftCards!.CreditedWithDeposits);

        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, exchange)).Outcome);

        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(!counted, deposit.OutsideLedger);
        Assert.Equal(counted ? 25m : null, deposit.SettlementCounted);
        Assert.Equal(counted, SettlementLedger.Counts(deposit, deposit.FirstSeen));
        // The sweep that makes up for a count that was missed finds nothing to do, and leaves it so.
        await ledger.SweepAsync();
        Assert.Equal(counted ? 25m : null, Assert.Single(await host.AllDepositsAsync()).SettlementCounted);

        // A deposit read at the exchange is counted on either, as before.
        host.Advance(TimeSpan.FromHours(1));
        host.OpenInvoice(Store, "inv-chain");
        await ReadAsync(host, account, host.Deposit("d-1", 10m));
        var read = await host.DepositAsync("d-1");
        var given = await host.DepositDecisions.AssignDepositAsync(Store, read.Id, "inv-chain");
        Assert.True(given.Ok, given.Error);
        read = await host.DepositAsync("d-1");
        Assert.False(read.OutsideLedger);
        Assert.Equal(10m, read.SettlementCounted);
    }

    // ---- What a balance shows ---------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_balance_read_while_nobody_knows_whether_a_card_was_redeemed_shows_nothing(bool depositsReachWallet)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var open = await EnterWithoutAnswerAsync(host, account, Listed);
        Assert.Null(open.Asset);
        var judge = host.Get<CreditedSince>();
        // The time of a balance is the database's time, as the time the code was sent is.
        var readAt = DateTimeOffset.UtcNow;

        // What the card holds is not known, so it may be any asset.
        var reading = await judge.JudgeAsync(account.AccountKey, "BTC", 100m, readAt, 100m, depositsReachWallet);

        Assert.Equal(CreditedSince.GiftCardText, reading.Uncounted);
        Assert.Null(reading.Credited);
        Assert.True(reading.Objects);
        // So it is for a balance whose time nobody wrote down.
        Assert.Equal(CreditedSince.GiftCardText, (await judge.JudgeAsync(account.AccountKey, "BTC", 100m, null, 100m, depositsReachWallet)).Uncounted);
        // A balance that is lower than before objects by itself, and nothing is asked about cards.
        var lower = await judge.JudgeAsync(account.AccountKey, "BTC", 100m, readAt, 99.99m, depositsReachWallet);
        Assert.True(lower is { Lower: true, Uncounted: null });
        // Another account's balance is not this card's.
        Assert.Null((await judge.JudgeAsync(account.AccountKey + "-other", "BTC", 100m, readAt, 100m, depositsReachWallet: false)).Uncounted);
    }

    [Fact]
    public async Task A_code_sent_more_than_five_minutes_before_a_balance_was_read_is_in_that_balance_if_it_was_redeemed()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), CreditedSince.GiftCardBookedWithin);
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var open = await EnterWithoutAnswerAsync(host, account, Listed);
        var judge = host.Get<CreditedSince>();
        var sent = open.SentAtByDatabase!.Value;

        var within = await judge.JudgeAsync(account.AccountKey, "USDT", 100m, sent + CreditedSince.GiftCardBookedWithin - TimeSpan.FromSeconds(1), 100m, false);
        var after = await judge.JudgeAsync(account.AccountKey, "USDT", 100m, sent + CreditedSince.GiftCardBookedWithin, 100m, false);

        Assert.Equal(CreditedSince.GiftCardText, within.Uncounted);
        Assert.True(after is { Uncounted: null, Objects: false });
    }

    [Fact]
    public async Task An_open_card_whose_asset_is_known_hides_only_the_balance_of_that_asset()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        // Read by its number before the code was sent, the card is known to hold USDT.
        var open = await EnterWithoutAnswerAsync(host, account, ReadFirst);
        Assert.Equal(GiftCardRedemptionState.Unknown, open.State);
        Assert.Equal("USDT", open.Asset);
        Assert.Equal(25m, open.Amount);
        var judge = host.Get<CreditedSince>();
        var readAt = DateTimeOffset.UtcNow;

        Assert.Equal(CreditedSince.GiftCardText, (await judge.JudgeAsync(account.AccountKey, "usdt", 100m, readAt, 100m, false)).Uncounted);
        Assert.Null((await judge.JudgeAsync(account.AccountKey, "BTC", 100m, readAt, 100m, false)).Uncounted);
    }

    [Theory]
    [InlineData(GiftCardRedemptionState.Sending, true)]
    [InlineData(GiftCardRedemptionState.Unknown, true)]
    [InlineData(GiftCardRedemptionState.Undecided, true)]
    [InlineData(GiftCardRedemptionState.Redeemed, false)]
    [InlineData(GiftCardRedemptionState.Refused, false)]
    [InlineData(GiftCardRedemptionState.NotRedeemed, false)]
    public async Task Only_a_card_whose_outcome_is_open_hides_what_a_balance_shows(GiftCardRedemptionState state, bool hides)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await EnterWithoutAnswerAsync(host, account, Listed);
        // A redeemed card has its money among the deposits; the one that has none is another test's.
        var deposit = state == GiftCardRedemptionState.Redeemed ? "'a-row-among-the-deposits'" : "NULL";
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"State\" = '{state}', \"DepositRowId\" = {deposit}");

        var reading = await host.Get<CreditedSince>().JudgeAsync(account.AccountKey, "USDT", 100m, DateTimeOffset.UtcNow, 100m, false);

        Assert.Equal(hides ? CreditedSince.GiftCardText : null, reading.Uncounted);
        Assert.Equal(hides, reading.Objects);
    }

    [Fact]
    public async Task A_redeemed_card_whose_money_is_no_row_among_the_deposits_hides_what_a_balance_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await EnterWithoutAnswerAsync(host, account, Listed);
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"State\" = 'Redeemed'");

        var reading = await host.Get<CreditedSince>().JudgeAsync(account.AccountKey, "USDT", 100m, DateTimeOffset.UtcNow, 100m, true);

        Assert.Equal(CreditedSince.GiftCardText, reading.Uncounted);
    }

    [Theory]
    [InlineData(ReadFirst, true)]
    [InlineData(Listed, false)]
    public async Task A_redeemed_card_hides_the_balance_of_a_wallet_deposits_do_not_reach_where_the_exchange_does_not_say_which_wallet_it_credits(
        string exchange, bool hides)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, exchange)).Outcome);
        var judge = host.Get<CreditedSince>();

        var reading = await judge.JudgeAsync(account.AccountKey, "USDT", 100m, before, 100m, depositsReachWallet: false);

        Assert.Equal(hides ? CreditedSince.GiftCardText : null, reading.Uncounted);
        // Another asset's balance is not raised by this card, and a balance read after the card was
        // credited holds it already.
        Assert.Null((await judge.JudgeAsync(account.AccountKey, "BTC", 100m, before, 100m, false)).Uncounted);
        Assert.Null((await judge.JudgeAsync(account.AccountKey, "USDT", 100m, DateTimeOffset.UtcNow.AddMinutes(1), 100m, false)).Uncounted);
        // Among the deposits credited since a balance, the card's money counts on either exchange: for a
        // wallet deposits reach, one deposit too many asks a person once too often and never once too rarely.
        await using var db = database.CreateContext();
        Assert.Equal(25m, await CreditedSince.StoredAsync(db, account.AccountKey, "USDT", before));
        Assert.Equal(0m, await CreditedSince.StoredAsync(db, account.AccountKey, "USDT", DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public async Task A_redeemed_card_hides_nothing_of_the_balance_of_another_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var other = await host.AddAccountAsync(Store, Listed);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.Equal(GiftCardOutcome.Credited, (await EnterAsync(host, account, ReadFirst)).Outcome);
        var judge = host.Get<CreditedSince>();

        var own = await judge.JudgeAsync(account.AccountKey, "USDT", 100m, before, 100m, depositsReachWallet: false);
        var others = await judge.JudgeAsync(other.AccountKey, "USDT", 100m, before, 100m, depositsReachWallet: false);

        Assert.Equal(CreditedSince.GiftCardText, own.Uncounted);
        Assert.Null(others.Uncounted);
    }
}
