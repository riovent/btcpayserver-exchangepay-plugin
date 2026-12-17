using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.Extensions.Logging;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What becomes of a gift card whose code was sent and whose outcome nobody knows: the exchange is asked
/// again, by its list of redeemed codes or by the card's number, until the entry is paid, is known not to
/// have been redeemed, or is left to a person.
/// </summary>
public sealed class GiftCardLookupTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-lookups";
    private const string Code = "WBcode-0001-ABCD";
    private const string Number = "6000100020003000";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly string Schema = ExchangePayConstants.DatabaseSchema;

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    /// <summary>An entry of this class's card whose answer never arrives.</summary>
    private static Task<FakeGiftCard> LoseAnswerAsync(TestHost host, TestAccount account, string exchange, bool redeemed, string invoiceId = "inv-1",
        string code = Code, decimal amount = 25m) =>
        GiftCardScene.LoseAnswerAsync(host, account, exchange, redeemed, invoiceId, code, Number, amount);

    // ---- The exchange's list of redeemed codes ----------------------------------------------------

    [Fact]
    public async Task A_code_whose_answer_was_lost_is_found_in_the_exchange_s_list_and_pays_the_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        var sentAt = host.Now;
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        Assert.Equal((Minute, TimeSpan.FromMinutes(10)), (GiftCardPayments.FirstLookup, GiftCardPayments.ListReach));

        // Nothing is asked before the first lookup is due, a minute after the send.
        host.Advance(Minute - Second);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Assert.Empty(Desk(account).Lookups);
        host.Advance(Second);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        // The list was asked about the code, from some minutes before the send on.
        Assert.Equal((Code, sentAt - GiftCardPayments.ListReach), Assert.Single(Desk(account).Lookups));
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, "USDT", 25m, "redemption-1"), (row.State, row.Asset, row.Amount, row.Reference));
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Equal(sentAt, row.SentAt);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal((DepositService.GiftCardIdPrefix + row.Id, "inv-1", Store, 25m), (deposit.DepositId, deposit.InvoiceId, deposit.StoreId, deposit.Amount));
        Assert.Equal(row.DepositRowId, deposit.Id);
        // The exchange gave no time of the redemption: the money's time is when it was found.
        Assert.Equal(host.Now, deposit.Timestamp);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m, "USDT", deposit.PaymentId), (payment.InvoiceId, payment.Amount, payment.Asset, payment.PaymentId));
        Assert.Equal("A WhiteBIT Code ending in ABCD was redeemed for this invoice: 25 USDT.", Assert.Single(host.Payments.Logs).Message);
        // The code went to the exchange once.
        Assert.Single(Desk(account).Requests);

        // What is settled is not looked at again.
        host.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Assert.Single(Desk(account).Lookups);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task The_exchange_s_time_of_a_redemption_that_a_lookup_finds_is_the_time_of_the_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Clock = host.Now + 2 * Second;
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        var redeemedAt = host.Now + 2 * Second;

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        Assert.Equal(redeemedAt, (await RowAsync(host)).RedeemedAt);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal((redeemedAt, host.Now), (deposit.Timestamp, deposit.FirstSeen));
        Assert.Equal(redeemedAt, Assert.Single(host.Payments.Added).ReceivedAt);
    }

    [Fact]
    public async Task A_code_the_list_does_not_have_counts_as_not_redeemed_only_five_minutes_after_it_was_sent()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        var sentAt = host.Now;
        await LoseAnswerAsync(host, account, Listed, redeemed: false);
        Assert.Equal(TimeSpan.FromMinutes(5), GiftCardPayments.AbsenceWait);

        // A minute after the send the list does not have the code. That may still change.
        host.Advance(Minute);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        var waiting = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Unknown, sentAt + GiftCardPayments.AbsenceWait), (waiting.State, waiting.NextLookupAt));
        Assert.NotNull(waiting.ProtectedCode);
        // Nothing is asked in between.
        host.Advance(4 * Minute - Second);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Assert.Single(Desk(account).Lookups);

        host.Advance(Second);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        Assert.Equal(2, Desk(account).Lookups.Count);
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, row.State);
        Assert.Equal("The exchange's list of redeemed codes does not have the code.", row.Detail);
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Information && l.Message.Contains("the code was not redeemed", StringComparison.Ordinal));

        // A code that was not redeemed can be entered again, and is redeemed this time.
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        Assert.Equal([GiftCardRedemptionState.NotRedeemed, GiftCardRedemptionState.Redeemed], (await RowsAsync(host)).Select(r => r.State));
        Assert.Equal(25m, Assert.Single(host.Payments.Added).Amount);
    }

    [Fact]
    public async Task An_entry_found_not_redeemed_waits_for_a_person_again_when_the_exchange_then_says_the_code_was_redeemed_before()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        // The exchange redeemed the card, lost the answer, and its list does not show the redemption.
        var card = await LoseAnswerAsync(host, account, Listed, redeemed: true);
        card.Reference = null;
        card.RedeemedElsewhere = true;
        host.Advance(GiftCardPayments.AbsenceWait);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, (await RowAsync(host)).State);

        // The payer enters the code again, as they may, and the exchange says it was redeemed before.
        var again = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.UsedText), (again.Outcome, again.Text.Template));
        var rows = await RowsAsync(host);
        Assert.Equal([GiftCardRedemptionState.Undecided, GiftCardRedemptionState.Refused], rows.Select(r => r.State));
        Assert.Equal(GiftCardPayments.DoubtedText, rows[0].Detail);
        Assert.Equal(GiftCardRefusal.AlreadyRedeemed, rows[1].Refusal);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("waits for a person again", StringComparison.Ordinal));
        Assert.Empty(host.Payments.Added);

        // The entry that waits holds the code's place: it is not sent a third time.
        host.Advance(Second);
        var third = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.InHandText), (third.Outcome, third.Text.Template));
        Assert.Equal(2, Desk(account).Requests.Count);
    }

    /// <summary>An entry of <see cref="Code"/> on the account that a lookup found not redeemed.</summary>
    private static async Task FoundNotRedeemedAsync(TestHost host, TestAccount account)
    {
        await LoseAnswerAsync(host, account, Listed, redeemed: false);
        host.Advance(GiftCardPayments.AbsenceWait);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, (await RowAsync(host)).State);
    }

    private static void NothingWaitsForAPersonAgain(TestHost host, GiftCardRedemptionData found)
    {
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, found.State);
        Assert.Equal("The exchange's list of redeemed codes does not have the code.", found.Detail);
        Assert.DoesNotContain(host.Logs.Of<GiftCardPayments>(), l => l.Message.Contains("waits for a person again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(FakeGiftCardDesk.WrongCode, GiftCardRefusal.WrongEntry)]
    [InlineData(FakeGiftCardDesk.NotAcceptedCode, GiftCardRefusal.NotAccepted)]
    [InlineData("something-new", GiftCardRefusal.Other)]
    [InlineData(FakeGiftCardDesk.LockedCode, GiftCardRefusal.LockedOut)]
    [InlineData(FakeGiftCardDesk.AccountCode, GiftCardRefusal.AccountCannot)]
    [InlineData(FakeGiftCardDesk.KeyCode, GiftCardRefusal.KeyCannot)]
    public async Task An_entry_found_not_redeemed_stays_so_when_the_code_is_then_turned_down_for_any_other_reason(string reason, GiftCardRefusal refusal)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await FoundNotRedeemedAsync(host, account);
        Desk(account).RedeemError = FakeGiftCardDesk.Refusal(ExchangeKind.WhiteBit, reason);

        await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        // Only "redeemed before" says something about the earlier entry. Any other no leaves what the lookup found.
        var rows = await RowsAsync(host);
        Assert.Equal([GiftCardRedemptionState.NotRedeemed, GiftCardRedemptionState.Refused], rows.Select(r => r.State));
        Assert.Equal(refusal, rows[1].Refusal);
        NothingWaitsForAPersonAgain(host, rows[0]);
    }

    [Fact]
    public async Task An_entry_found_not_redeemed_stays_so_when_another_account_is_told_the_code_was_redeemed_before()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var other = await AccountAsync(host, "store-lookups-2", Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice("store-lookups-2", "inv-2");
        await FoundNotRedeemedAsync(host, account);
        // The same letters at another account are another card, and that one was redeemed somewhere before.
        Desk(other).Add(Code, "USDT", 7m).RedeemedElsewhere = true;

        var answer = await Cards(host).EnterAsync(Entry("inv-2", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.UsedText), (answer.Outcome, answer.Text.Template));
        var rows = await RowsAsync(host);
        Assert.Equal([(account.AccountKey, GiftCardRedemptionState.NotRedeemed), (other.AccountKey, GiftCardRedemptionState.Refused)],
            rows.Select(r => (r.AccountKey, r.State)));
        Assert.Equal(GiftCardRefusal.AlreadyRedeemed, rows[1].Refusal);
        NothingWaitsForAPersonAgain(host, rows[0]);
    }

    [Fact]
    public async Task An_entry_found_not_redeemed_stays_so_when_another_code_of_the_account_is_said_to_have_been_redeemed_before()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await FoundNotRedeemedAsync(host, account);
        Desk(account).Add("WBcode-0002-EFGH", "USDT", 7m).RedeemedElsewhere = true;

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, "WBcode-0002-EFGH"));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.UsedText), (answer.Outcome, answer.Text.Template));
        var rows = await RowsAsync(host);
        Assert.Equal([(GiftCardPayments.HashOf(Code), GiftCardRedemptionState.NotRedeemed), (GiftCardPayments.HashOf("WBcode-0002-EFGH"), GiftCardRedemptionState.Refused)],
            rows.Select(r => (r.CodeHash, r.State)));
        Assert.Equal(GiftCardRefusal.AlreadyRedeemed, rows[1].Refusal);
        NothingWaitsForAPersonAgain(host, rows[0]);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 32)]
    [InlineData(7, 60)]
    [InlineData(8, 60)]
    [InlineData(500, 60)]
    public void The_wait_after_a_lookup_that_failed_doubles_from_a_minute_up_to_an_hour(int lookups, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), GiftCardPayments.StepAfter(lookups));

    [Fact]
    public async Task Lookups_that_fail_are_made_again_at_growing_intervals_and_end_with_a_person_after_a_day()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        var sentAt = host.Now;
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        Desk(account).ListError = new HttpRequestException("The connection was reset.");
        Assert.Equal(TimeSpan.FromHours(24), GiftCardPayments.LookupFor);

        var waits = new List<double>();
        var row = await RowAsync(host);
        while (row.State == GiftCardRedemptionState.Unknown)
        {
            // A second before it is due nothing is asked.
            var asked = Desk(account).Lookups.Count;
            host.Advance(row.NextLookupAt!.Value - host.Now - Second);
            Assert.Equal(0, await Cards(host).LookUpAsync());
            Assert.Equal(asked, Desk(account).Lookups.Count);
            host.Advance(Second);
            var before = host.Now;
            var ended = await Cards(host).LookUpAsync();
            Assert.Equal(asked + 1, Desk(account).Lookups.Count);
            row = await RowAsync(host);
            Assert.Equal(asked + 1, row.Lookups);
            Assert.Equal("The outcome could not be looked up: The exchange could not be reached.", row.Detail);
            if (row.State == GiftCardRedemptionState.Unknown)
            {
                Assert.Equal(0, ended);
                waits.Add((row.NextLookupAt!.Value - before).TotalMinutes);
            }
            else
            {
                Assert.Equal(1, ended);
            }
        }

        Assert.Equal([1, 2, 4, 8, 16, 32], waits.Take(6));
        Assert.All(waits.Skip(6), wait => Assert.Equal(60, wait));
        // A day after the send the lookups stop, and a person decides.
        Assert.Equal(GiftCardRedemptionState.Undecided, row.State);
        Assert.True(host.Now >= sentAt + GiftCardPayments.LookupFor);
        Assert.True(host.Now < sentAt + GiftCardPayments.LookupFor + GiftCardPayments.LongestLookupStep);
        Assert.Null(row.NextLookupAt);
        Assert.Null(row.ProtectedCode);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("a person has to decide", StringComparison.Ordinal));
        var lookups = Desk(account).Lookups.Count;
        host.Advance(TimeSpan.FromHours(3));
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Assert.Equal(lookups, Desk(account).Lookups.Count);
    }

    [Fact]
    public async Task A_lookup_that_fails_once_is_made_up_for_by_the_next()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        Desk(account).ListError = new HttpRequestException("The connection was reset.");
        host.Advance(Minute);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Desk(account).ListError = null;

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, 1), (row.State, row.Lookups));
        Assert.Equal(25m, Assert.Single(host.Payments.Added).Amount);
    }

    [Fact]
    public async Task A_redemption_a_lookup_finds_for_an_invoice_that_cannot_take_it_any_more_stays_with_the_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        host.Payments.UnavailableInvoices.Add("inv-1");

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Null(deposit.InvoiceId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal("Redeemed from a WhiteBIT Code at the checkout of invoice inv-1, which could not take the payment.", deposit.Reason);
        Assert.Empty(host.Payments.Added);
    }

    [Fact]
    public async Task A_run_takes_twenty_entries_the_longest_due_first_and_the_next_run_the_rest()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Assert.Equal(20, GiftCardPayments.LookupBatch);
        // Twenty-two codes were sent and none was answered; the exchange redeemed them all. One is not due yet.
        await using (var db = database.CreateContext())
        {
            for (var nth = 1; nth <= 22; nth++)
            {
                var code = $"WBcode-{nth:D4}-LIST";
                Desk(account).Add(code, "USDT", nth).Reference = "listed-" + nth;
                db.GiftCardRedemptions.Add(new GiftCardRedemptionData
                {
                    Id = $"entry-{nth:D2}", StoreId = Store, InvoiceId = "inv-1", AccountId = account.Id, AccountKey = account.AccountKey,
                    CodeHash = GiftCardPayments.HashOf(code), CodeHint = "LIST", ProtectedCode = host.Secrets.Protect(code),
                    State = nth % 2 == 0 ? GiftCardRedemptionState.Unknown : GiftCardRedemptionState.Sending,
                    CreatedAt = host.Now, SentAt = host.Now, UpdatedAt = host.Now, LookupUntil = host.Now + GiftCardPayments.LookupFor,
                    // The higher its number, the longer the entry is due. The first is due in a second.
                    NextLookupAt = nth == 1 ? host.Now + Second : host.Now - nth * Second
                });
            }
            await db.SaveChangesAsync();
        }
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"SentAtByDatabase\" = now()");

        Assert.Equal(20, await Cards(host).LookUpAsync());

        var open = (await RowsAsync(host)).Where(r => r.State != GiftCardRedemptionState.Redeemed).Select(r => r.Id).Order();
        Assert.Equal(["entry-01", "entry-02"], open);
        Assert.Equal(Enumerable.Range(3, 20).Reverse().Select(nth => (decimal)nth), host.Payments.Added.Select(p => p.Amount));
        Assert.Equal(1, await Cards(host).LookUpAsync());
        host.Advance(Second);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(22, host.Payments.Added.Count);
        Assert.Equal(Enumerable.Range(1, 22).Sum(), host.Payments.Added.Sum(p => p.Amount));
    }

    // ---- The card's number ------------------------------------------------------------------------

    [Fact]
    public async Task Where_the_exchange_lists_nothing_a_card_that_can_still_be_redeemed_was_not_redeemed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        var sentAt = host.Now;
        await LoseAnswerAsync(host, account, ReadFirst, redeemed: false);
        var reads = Desk(account).NumbersRead.Count;

        host.Advance(Minute);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        Assert.Equal(sentAt + GiftCardPayments.AbsenceWait, (await RowAsync(host)).NextLookupAt);
        host.Advance(4 * Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        // The card was read by its number twice more; the list was never asked, and no code is kept.
        Assert.Equal(reads + 2, Desk(account).NumbersRead.Count);
        Assert.Empty(Desk(account).Lookups);
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, row.State);
        Assert.Equal("Read by its number after the code was sent, the card could still be redeemed.", row.Detail);
        Assert.Empty(await host.AllDepositsAsync());
        // The reads of a lookup are no entries: nothing is written down for them.
        Assert.Single(await RowsAsync(host));
    }

    [Fact]
    public async Task Where_the_exchange_lists_nothing_a_card_that_can_no_longer_be_redeemed_is_left_to_a_person()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, ReadFirst, redeemed: true);

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        // A read by number does not say who redeemed the card, so nothing is credited on its word.
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Undecided, row.State);
        Assert.Equal("Read by its number, the card can no longer be redeemed. The exchange does not say which account redeemed it.", row.Detail);
        Assert.Equal(("USDT", 25m), (row.Asset, row.Amount));
        Assert.Null(row.NextLookupAt);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("a person has to decide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_read_by_number_that_fails_is_made_again_later()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, ReadFirst, redeemed: true);
        Desk(account).CheckError = new TaskCanceledException("Too slow.");

        host.Advance(Minute);
        Assert.Equal(0, await Cards(host).LookUpAsync());

        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Unknown, 1, host.Now + Minute), (row.State, row.Lookups, row.NextLookupAt));
        Assert.Equal("The outcome could not be looked up: The exchange did not answer in time.", row.Detail);
    }

    // ---- What no lookup can settle ----------------------------------------------------------------

    public static TheoryData<string, string> Unanswerable => new()
    {
        { "key-replaced", "The account's API key was replaced after the code was sent, so the outcome cannot be looked up with it." },
        { "account-gone", "The account is no longer connected, so the outcome cannot be looked up." },
        { "account-of-another-exchange-account", "The account is no longer connected, so the outcome cannot be looked up." },
        { "code-unreadable", "The code is no longer readable on this server, so the exchange's list of redeemed codes cannot be asked about it." },
        { "code-missing", "The code is no longer readable on this server, so the exchange's list of redeemed codes cannot be asked about it." }
    };

    [Theory]
    [MemberData(nameof(Unanswerable))]
    public async Task An_entry_no_lookup_can_settle_is_left_to_a_person_and_the_exchange_is_not_asked(string what, string detail)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        var sql = what switch
        {
            // A key of which nothing shows that it belongs to the same exchange account knows nothing of what the old one sent.
            "key-replaced" => $"UPDATE \"{Schema}\".\"Accounts\" SET \"KeyChangedAt\" = now() WHERE \"Id\" = '{account.Id}'",
            "account-gone" => $"DELETE FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = '{account.Id}'",
            "account-of-another-exchange-account" => $"UPDATE \"{Schema}\".\"Accounts\" SET \"AccountKey\" = 'whitebit:someone-else' WHERE \"Id\" = '{account.Id}'",
            "code-unreadable" => $"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"ProtectedCode\" = 'protected-by-other-keys'",
            _ => $"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"ProtectedCode\" = NULL"
        };
        await database.ExecuteAsync(sql);

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Undecided, detail), (row.State, row.Detail));
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Empty(Desk(account).Lookups);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        // The entry holds the code's place: it is never sent again.
        host.Advance(Second);
        Assert.Equal(0, await Cards(host).LookUpAsync());
    }

    [Fact]
    public async Task A_key_that_was_replaced_before_the_code_was_sent_looks_the_code_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"KeyChangedAt\" = now() WHERE \"Id\" = '{account.Id}'");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task An_account_whose_key_cannot_be_read_any_more_is_asked_again_later_like_an_exchange_that_fails()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        var credentials = (await host.AccountRowAsync(account.Id)).Credentials;
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Credentials\" = 'not-what-was-stored' WHERE \"Id\" = '{account.Id}'");

        host.Advance(Minute);
        Assert.Equal(0, await Cards(host).LookUpAsync());

        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Unknown, 1), (row.State, row.Lookups));
        Assert.Equal("The outcome could not be looked up: The stored API key can't be read on this server. Enter the key again.", row.Detail);
        // The key is readable again (the server got its keys back): the next lookup settles the entry.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Credentials\" = '{credentials}' WHERE \"Id\" = '{account.Id}'");
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
    }

    // ---- The account under an open entry ----------------------------------------------------------

    [Fact]
    public async Task An_account_is_not_removed_while_a_code_sent_for_it_is_looked_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: false);

        var refused = await host.Accounts.DeleteAsync(Store, account.Id);

        Assert.False(refused.Ok);
        Assert.Equal([AccountService.GiftCardLookedUpText], refused.Errors);
        Assert.NotNull(await host.Accounts.GetAsync(Store, account.Id));

        // Once the lookups have settled the entry, the account can go.
        host.Advance(GiftCardPayments.AbsenceWait);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, (await RowAsync(host)).State);
    }

    [Fact]
    public async Task An_entry_whose_code_is_still_on_its_way_holds_its_account_like_one_that_is_looked_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        // The server stopped after the code was sent and before any answer was written down: the entry
        // still reads as on its way.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"State\" = 'Sending' WHERE \"AccountId\" = '{account.Id}'");
        Assert.Equal(GiftCardRedemptionState.Sending, (await RowAsync(host)).State);

        var removal = await host.Accounts.DeleteAsync(Store, account.Id);
        var role = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.Equal([AccountService.GiftCardLookedUpText], removal.Errors);
        Assert.Equal([AccountService.GiftCardHoldsReceivingAccountText], role.Errors);
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(account.Id)).Role);
    }

    [Fact]
    public async Task An_entry_that_is_looked_up_holds_its_own_account_and_no_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var other = await host.AddAccountAsync(Store, ReadFirst);
        var third = await host.AddAccountAsync(Store, "okx");
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);

        // No code was sent for these two: one can become a main account, and the other can go.
        var role = await host.Accounts.UpdateAsync(Store, other.Id, new AccountUpdate { Role = AccountRole.Main });
        var removal = await host.Accounts.DeleteAsync(Store, third.Id);

        Assert.True(role.Ok, string.Join(" ", role.Errors));
        Assert.True(removal.Ok, string.Join(" ", removal.Errors));
        Assert.Null(await host.Accounts.GetAsync(Store, third.Id));
        // The account the code was sent for stays held.
        Assert.Equal([AccountService.GiftCardLookedUpText], (await host.Accounts.DeleteAsync(Store, account.Id)).Errors);
    }

    [Fact]
    public async Task An_account_does_not_become_a_main_account_while_a_code_sent_for_it_is_looked_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);

        var refused = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.Equal([AccountService.GiftCardHoldsReceivingAccountText], refused.Errors);
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal((AccountRole.Receive, true), (row.Role, row.TakeGiftCards));

        // Once the lookups have found the card and paid the invoice, the role can change.
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(25m, Assert.Single(host.Payments.Added).Amount);
        Assert.True((await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Role = AccountRole.Main })).Ok);
    }

    [Fact]
    public async Task A_card_found_redeemed_on_an_account_that_is_a_main_account_by_then_pays_its_invoice_and_is_not_counted_for_settlement()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, new SettlementSettings { Enabled = true }, "user-1"));
        host.Advance(Second);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true);
        // No save lets this happen. A row that says so all the same must not put money into a ledger no
        // main account has.
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"Accounts\" SET \"Role\" = 'Main', \"TakeGiftCards\" = false WHERE \"Id\" = '{account.Id}'");

        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());

        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(("inv-1", 25m, true), (deposit.InvoiceId, deposit.Amount, deposit.OutsideLedger));
        Assert.Null(deposit.SettlementCounted);
        Assert.Equal(25m, Assert.Single(host.Payments.Added).Amount);
    }

    public static TheoryData<string> ChangesUnderAnEntry => ["removed", "switched-off", "disabled", "key-replaced", "key-of-another-account", "key-refused", "main"];

    [Theory]
    [MemberData(nameof(ChangesUnderAnEntry))]
    public async Task An_account_that_changes_between_the_look_at_it_and_the_send_gets_no_code(string what)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m, number: Number);
        var set = what switch
        {
            "switched-off" => "\"TakeGiftCards\" = false",
            "disabled" => "\"Enabled\" = false",
            "key-replaced" => "\"Credentials\" = 'a-new-key'",
            "key-of-another-account" => "\"KeyChangedAt\" = now()",
            "key-refused" => "\"AuthFailedAt\" = now()",
            _ => "\"Role\" = 'Main'"
        };
        // The card is read by its number first. While the exchange answers that, the merchant changes the account.
        Desk(account).OnCheck = () => database.ExecuteAsync(what == "removed"
            ? $"DELETE FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = '{account.Id}'"
            : $"UPDATE \"{Schema}\".\"Accounts\" SET {set} WHERE \"Id\" = '{account.Id}'").GetAwaiter().GetResult();

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 25m));

        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.NotAskedText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Information && l.Message.Contains("was changed or removed", StringComparison.Ordinal));
    }
}
