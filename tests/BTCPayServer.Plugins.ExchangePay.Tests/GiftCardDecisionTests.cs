using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a person decides about an entry of a gift card that no lookup could settle: that the exchange
/// redeemed the code, or that it did not.
/// </summary>
public sealed class GiftCardDecisionTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-card-decisions";
    private const string User = "user-who-decides";
    private const string Code = "GCcode-0001-WXYZ";
    private const string Number = "6000100020003000";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly string Schema = ExchangePayConstants.DatabaseSchema;

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    /// <summary>
    /// An entry that waits for a person and knows what its card holds: the card was read by its number
    /// before the code was sent, the answer was lost, and a later read says only that the card is used up.
    /// </summary>
    private static async Task<GiftCardRedemptionData> WaitingWithMoneyAsync(TestHost host, TestAccount account)
    {
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, ReadFirst, redeemed: true, "inv-1", Code, Number);
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Undecided, "USDT", 25m), (row.State, row.Asset, row.Amount));
        return row;
    }

    /// <summary>
    /// An entry that waits for a person and does not know what its card holds: the code was sent unseen,
    /// the answer was lost, and the code can no longer be read to ask the exchange's list about it.
    /// </summary>
    private async Task<GiftCardRedemptionData> WaitingWithoutMoneyAsync(TestHost host, TestAccount account, bool redeemed = true)
    {
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed, "inv-1", Code, Number);
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"ProtectedCode\" = NULL");
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Undecided, row.State);
        Assert.Null(row.Asset);
        Assert.Null(row.Amount);
        return row;
    }

    private async Task<List<DecisionData>> DecisionsAsync()
    {
        await using var db = database.CreateContext();
        return await db.Decisions.AsNoTracking().OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync();
    }

    private static Task<GiftCardDecision> SayAsync(TestHost host, GiftCardRedemptionData row, bool redeemed, string? note = null, string store = Store,
        bool looked = true, DateTimeOffset? seen = null, string? entryId = null) =>
        redeemed
            ? Cards(host).RedeemedByPersonAsync(store, User, entryId ?? row.Id, seen ?? row.UpdatedAt, looked, note)
            : Cards(host).NotRedeemedByPersonAsync(store, User, entryId ?? row.Id, seen ?? row.UpdatedAt, looked, note);

    // ---- The exchange redeemed it -----------------------------------------------------------------

    [Fact]
    public async Task A_person_s_word_that_the_exchange_redeemed_a_card_whose_money_is_known_pays_the_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.Advance(Minute);

        var said = await SayAsync(host, waiting, redeemed: true, note: "  Seen in the account's history.  ");

        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Equal(GiftCardOutcome.Credited, said.Money);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, "USDT", 25m), (row.State, row.Asset, row.Amount));
        Assert.Equal("A person said that the exchange redeemed the code. Their note: Seen in the account's history.", row.Detail);
        Assert.Equal(host.Now, row.UpdatedAt);
        // The money is a row among the deposits that belongs to the invoice, exactly as for a card the
        // exchange answered about, with the time the code was sent as the time of the money.
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal((DepositService.GiftCardIdPrefix + row.Id, "inv-1", Store, 25m, "USDT"),
            (deposit.DepositId, deposit.InvoiceId, deposit.StoreId, deposit.Amount, deposit.Asset));
        Assert.Equal(row.DepositRowId, deposit.Id);
        Assert.Equal(AttributionKind.Matched, deposit.Attribution);
        Assert.Equal(row.SentAt, deposit.Timestamp);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m, "USDT", deposit.PaymentId), (payment.InvoiceId, payment.Amount, payment.Asset, payment.PaymentId));
        Assert.EndsWith("ending in WXYZ was redeemed for this invoice: 25 USDT.", Assert.Single(host.Payments.Logs).Message, StringComparison.Ordinal);
        // The decision is on record: who, what about, and what they typed.
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal(said.Outcome.DecisionId, decision.Id);
        Assert.Equal((Store, User, GiftCardPayments.RedeemedAction, account.Id, "Seen in the account's history."),
            (decision.StoreId, decision.UserId, decision.Action, decision.AccountId, decision.Note));
        var details = JObject.Parse(decision.Details);
        Assert.Equal((row.Id, "inv-1", "WXYZ", "USDT", 25m),
            ((string?)details["entry"], (string?)details["invoice"], (string?)details["codeEnding"], (string?)details["asset"], (decimal?)details["amount"]));
        // The code went to the exchange once, and the decision asked the exchange nothing.
        Assert.Single(Desk(account).Requests);
    }

    [Fact]
    public async Task A_person_s_word_that_the_exchange_redeemed_a_card_nobody_knows_the_money_of_ends_the_entry_and_writes_no_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await WaitingWithoutMoneyAsync(host, account);
        host.Advance(Minute);

        var said = await SayAsync(host, waiting, redeemed: true);

        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Null(said.Money);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, GiftCardPayments.SaidRedeemedUnwrittenText), (row.State, row.Detail));
        Assert.Equal((null, null, null), (row.Asset, row.Amount, row.DepositRowId));
        Assert.Equal((row.SentAt, host.Now), (row.RedeemedAt, row.UpdatedAt));
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Empty(host.Payments.Logs);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((said.Outcome.DecisionId, GiftCardPayments.RedeemedUnwrittenAction, account.Id, ""),
            (decision.Id, decision.Action, decision.AccountId, decision.Note));

        // The code keeps its place: a payer who enters it again is told so, and it is not sent again.
        var again = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.RedeemedForThisText), (again.Outcome, again.Text.Template));
        Assert.Single(Desk(account).Requests);
    }

    [Fact]
    public async Task A_card_a_person_said_was_redeemed_with_nothing_written_still_hides_what_a_balance_shows()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await WaitingWithoutMoneyAsync(host, account);
        Assert.True((await SayAsync(host, waiting, redeemed: true)).Outcome.Written);
        var judge = host.Get<CreditedSince>();

        // Its money is in the account and is no row among the deposits, whatever asset it is.
        var reading = await judge.JudgeAsync(account.AccountKey, "USDT", 100m, DateTimeOffset.UtcNow, 100m, depositsReachWallet: false);
        Assert.Equal(CreditedSince.GiftCardText, reading.Uncounted);
        Assert.Equal(CreditedSince.GiftCardText, (await judge.JudgeAsync(account.AccountKey, "BTC", 100m, DateTimeOffset.UtcNow, 100m, true)).Uncounted);
        // A balance read long enough after the code was sent holds the money already.
        var later = DateTimeOffset.UtcNow + CreditedSince.GiftCardBookedWithin + Minute;
        Assert.Null((await judge.JudgeAsync(account.AccountKey, "USDT", 100m, later, 100m, false)).Uncounted);
    }

    [Fact]
    public async Task A_deposit_at_about_the_time_of_a_card_a_person_said_was_redeemed_with_nothing_written_waits_and_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await WaitingWithoutMoneyAsync(host, account);
        Assert.True((await SayAsync(host, waiting, redeemed: true)).Outcome.Written);

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], [host.Deposit("d-1", 25m)], host.Now);

        Assert.Equal(0, summary.Attributed);
        Assert.Equal(DepositService.BesideUnwrittenGiftCardReason("inv-1"), (await host.DepositAsync("d-1")).Reason);
        Assert.Empty(host.Payments.Added);
    }

    [Theory]
    [InlineData("account-gone")]
    [InlineData("account-of-another-exchange-account")]
    public async Task A_person_s_word_writes_no_money_where_the_account_the_code_was_sent_for_is_no_longer_connected(string what)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, ReadFirst, redeemed: true, "inv-1", Code, Number);
        await database.ExecuteAsync(what == "account-gone"
            ? $"DELETE FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = '{account.Id}'"
            : $"UPDATE \"{Schema}\".\"Accounts\" SET \"AccountKey\" = 'binance:someone-else' WHERE \"Id\" = '{account.Id}'");
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        var waiting = await RowAsync(host);
        // What the card holds is known, from the read before the code was sent.
        Assert.Equal((GiftCardRedemptionState.Undecided, "USDT", 25m), (waiting.State, waiting.Asset, waiting.Amount));

        var said = await SayAsync(host, waiting, redeemed: true);

        // Nothing says that the money is in an account this store still has: nothing is credited.
        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Null(said.Money);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, GiftCardPayments.SaidRedeemedUnwrittenText, null), (row.State, row.Detail, row.DepositRowId));
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((GiftCardPayments.RedeemedUnwrittenAction, what == "account-gone" ? null : account.Id), (decision.Action, decision.AccountId));
    }

    [Fact]
    public async Task A_card_a_person_says_was_redeemed_for_an_invoice_that_cannot_take_it_any_more_stays_with_the_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.Payments.UnavailableInvoices.Add("inv-1");

        var said = await SayAsync(host, waiting, redeemed: true);

        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Equal(GiftCardOutcome.Kept, said.Money);
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Redeemed, row.State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal((row.DepositRowId, null, AttributionKind.Unmatched), (deposit.Id, deposit.InvoiceId, deposit.Attribution));
        Assert.Empty(host.Payments.Added);
        Assert.Equal(GiftCardPayments.RedeemedAction, Assert.Single(await DecisionsAsync()).Action);
    }

    [Theory]
    [InlineData(null, 25, true, true, false)]
    [InlineData(" ", 25, true, true, false)]
    [InlineData("USDT", null, true, true, false)]
    [InlineData("USDT", 0, true, true, false)]
    [InlineData("USDT", 25, false, true, false)]
    [InlineData("USDT", 25, true, false, false)]
    [InlineData("USDT", 25, true, true, true)]
    public void The_money_of_a_card_is_known_where_the_entry_has_its_asset_and_amount_and_its_account_is_still_the_one(string? asset, int? amount,
        bool connected, bool sameKey, bool known)
    {
        var row = new GiftCardRedemptionData
        {
            Id = "entry", StoreId = Store, InvoiceId = "inv-1", AccountId = "account", AccountKey = "binance:key", CodeHash = "hash", CodeHint = "WXYZ",
            Asset = asset, Amount = amount
        };
        var account = !connected ? null : new AccountData
        {
            Id = "account", StoreId = Store, Exchange = ReadFirst, Label = "An account", AccountKey = sameKey ? "binance:key" : "binance:other"
        };

        Assert.Equal(known, GiftCardPayments.KnowsMoney(row, account));
    }

    [Fact]
    public void The_money_of_a_card_is_not_known_on_an_account_of_an_exchange_without_gift_cards()
    {
        var row = new GiftCardRedemptionData
        {
            Id = "entry", StoreId = Store, InvoiceId = "inv-1", AccountId = "account", AccountKey = "okx:key", CodeHash = "hash", CodeHint = "WXYZ",
            Asset = "USDT", Amount = 25m
        };
        var account = new AccountData { Id = "account", StoreId = Store, Exchange = "okx", Label = "An account", AccountKey = "okx:key" };

        Assert.False(GiftCardPayments.KnowsMoney(row, account));
    }

    // ---- The exchange did not redeem it -----------------------------------------------------------

    [Fact]
    public async Task A_person_s_word_that_the_exchange_did_not_redeem_a_card_frees_its_code()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await WaitingWithoutMoneyAsync(host, account, redeemed: false);
        host.Advance(Minute);

        var said = await SayAsync(host, waiting, redeemed: false, note: "Nothing in the history.");

        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Null(said.Money);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.NotRedeemed, "A person said that the exchange did not redeem the code. Their note: Nothing in the history."),
            (row.State, row.Detail));
        Assert.Equal((null, null, host.Now), (row.DepositRowId, row.NextLookupAt, row.UpdatedAt));
        Assert.Empty(await host.AllDepositsAsync());
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((said.Outcome.DecisionId, Store, User, GiftCardPayments.NotRedeemedAction, account.Id, "Nothing in the history."),
            (decision.Id, decision.StoreId, decision.UserId, decision.Action, decision.AccountId, decision.Note));
        Assert.Equal(waiting.Id, decision.GiftCardId);

        // The payer enters the code again, and this time the exchange's answer arrives.
        host.Advance(Minute);
        var again = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        Assert.Equal(GiftCardOutcome.Credited, again.Outcome);
        Assert.Equal(2, Desk(account).Requests.Count);
        Assert.Equal([GiftCardRedemptionState.NotRedeemed, GiftCardRedemptionState.Redeemed], (await RowsAsync(host)).Select(r => r.State));
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_person_s_word_that_the_exchange_did_not_redeem_a_card_whose_money_is_known_writes_no_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.Advance(Minute);

        var said = await SayAsync(host, waiting, redeemed: false);

        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Null(said.Money);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.NotRedeemed, GiftCardPayments.SaidNotRedeemedText), (row.State, row.Detail));
        Assert.Null(row.DepositRowId);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Equal(GiftCardPayments.NotRedeemedAction, Assert.Single(await DecisionsAsync()).Action);
    }

    [Fact]
    public async Task An_entry_a_person_closed_as_not_redeemed_waits_again_when_the_exchange_then_says_the_code_was_redeemed_before()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        // The exchange did redeem the card; the person who looked did not find it.
        var waiting = await WaitingWithoutMoneyAsync(host, account);
        Assert.True((await SayAsync(host, waiting, redeemed: false)).Outcome.Written);
        host.Advance(Minute);

        var again = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.UsedText), (again.Outcome, again.Text.Template));
        var rows = await RowsAsync(host);
        Assert.Equal([GiftCardRedemptionState.Undecided, GiftCardRedemptionState.Refused], rows.Select(r => r.State));
        Assert.Equal(GiftCardPayments.DoubtedText, rows[0].Detail);

        // The person looks again and decides the other way; both decisions stay on record.
        var said = await SayAsync(host, rows[0], redeemed: true);
        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowsAsync(host))[0].State);
        Assert.Equal([GiftCardPayments.NotRedeemedAction, GiftCardPayments.RedeemedUnwrittenAction], (await DecisionsAsync()).Select(d => d.Action));
    }

    // ---- What a decision is refused for -----------------------------------------------------------

    [Theory]
    [InlineData("box-not-ticked", true)]
    [InlineData("box-not-ticked", false)]
    [InlineData("another-store", true)]
    [InlineData("another-store", false)]
    [InlineData("another-store-box-not-ticked", true)]
    [InlineData("no-such-entry", true)]
    [InlineData("changed-since-the-page", true)]
    [InlineData("changed-since-the-page", false)]
    [InlineData("page-gave-no-time", false)]
    public async Task A_decision_that_is_refused_says_why_and_changes_nothing(string what, bool redeemed)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.Advance(Minute);

        var said = what switch
        {
            "box-not-ticked" => await SayAsync(host, waiting, redeemed, looked: false),
            "another-store" => await SayAsync(host, waiting, redeemed, store: "another-store"),
            "another-store-box-not-ticked" => await SayAsync(host, waiting, redeemed, store: "another-store", looked: false),
            "no-such-entry" => await SayAsync(host, waiting, redeemed, entryId: "no-such-entry"),
            "changed-since-the-page" => await SayAsync(host, waiting, redeemed, seen: waiting.UpdatedAt - TimeSpan.FromTicks(10)),
            _ => await SayAsync(host, waiting, redeemed, seen: DateTimeOffset.MinValue)
        };

        var why = what switch
        {
            "box-not-ticked" => GiftCardPayments.LookFirstText,
            "another-store" or "another-store-box-not-ticked" or "no-such-entry" => SettlementDecisions.NotThisStoreText,
            _ => GiftCardPayments.EntryChangedText
        };
        Assert.Equal((false, why, null, null), (said.Outcome.Written, said.Outcome.Refusal, said.Outcome.DecisionId, said.Money));
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Undecided, waiting.Detail, waiting.UpdatedAt), (row.State, row.Detail, row.UpdatedAt));
        Assert.Empty(await DecisionsAsync());
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
    }

    [Theory]
    [InlineData(GiftCardRedemptionState.Sending)]
    [InlineData(GiftCardRedemptionState.Unknown)]
    [InlineData(GiftCardRedemptionState.Redeemed)]
    [InlineData(GiftCardRedemptionState.Refused)]
    [InlineData(GiftCardRedemptionState.NotRedeemed)]
    public async Task Only_an_entry_that_waits_for_a_decision_takes_one(GiftCardRedemptionState state)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"State\" = '{state}'");

        var redeemed = await SayAsync(host, waiting, redeemed: true);
        var not = await SayAsync(host, waiting, redeemed: false);

        Assert.Equal(GiftCardPayments.NotWaitingText, redeemed.Outcome.Refusal);
        Assert.Equal(GiftCardPayments.NotWaitingText, not.Outcome.Refusal);
        Assert.Equal(state, (await RowAsync(host)).State);
        Assert.Empty(await DecisionsAsync());
        Assert.Empty(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task Of_two_decisions_about_one_entry_at_the_same_moment_one_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);

        var both = await Task.WhenAll(
            Task.Run(() => SayAsync(host, waiting, redeemed: true)),
            Task.Run(() => SayAsync(host, waiting, redeemed: false)));

        var written = Assert.Single(both, b => b.Outcome.Written);
        var refused = Assert.Single(both, b => !b.Outcome.Written);
        Assert.Equal(GiftCardPayments.NotWaitingText, refused.Outcome.Refusal);
        Assert.Equal(written.Outcome.DecisionId, Assert.Single(await DecisionsAsync()).Id);
        var row = await RowAsync(host);
        Assert.Equal(written.Money is null ? GiftCardRedemptionState.NotRedeemed : GiftCardRedemptionState.Redeemed, row.State);
        Assert.Equal(written.Money is null ? 0 : 1, (await host.AllDepositsAsync()).Count);
    }

    [Fact]
    public async Task A_decision_waits_for_the_account_s_turn_and_gives_up_when_a_card_is_being_redeemed_for_too_long()
    {
        await using var host = await TestHost.CreateAsync(database, configure: services =>
        {
            var clock = (TimeProvider)services.Last(d => d.ServiceType == typeof(TimeProvider)).ImplementationInstance!;
            services.AddSingleton<TimeProvider>(new ShortWaits(clock));
        });
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add("GCcode-0002-EFGH", "USDT", 5m, number: "6000100020003001");
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Desk(account).BeforeRedeem = async _ =>
        {
            arrived.TrySetResult();
            await release.Task;
        };
        var entering = Task.Run(() => Cards(host).EnterAsync(
            Entry("inv-2", ReadFirst, "GCcode-0002-EFGH", "6000100020003001", confirmAsset: "USDT", confirmAmount: 5m)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The exchange takes its time with another card of the account: the decision gives up waiting.
        var busy = await SayAsync(host, waiting, redeemed: true);
        release.SetResult();

        Assert.Equal((false, GiftCardPayments.DecisionBusyText), (busy.Outcome.Written, busy.Outcome.Refusal));
        Assert.Equal(GiftCardOutcome.Credited, (await entering).Outcome);
        Assert.Empty(await DecisionsAsync());
        Assert.Equal(GiftCardRedemptionState.Undecided, (await RowsAsync(host))[0].State);

        // With the account free again, the same decision goes through.
        var said = await SayAsync(host, waiting, redeemed: true);
        Assert.True(said.Outcome.Written, said.Outcome.Refusal);
        Assert.Equal(GiftCardOutcome.Credited, said.Money);
    }
}
