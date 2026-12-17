using System.Security.Claims;
using BTCPayServer.Controllers;
using BTCPayServer.Models.StoreViewModels;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Exchanges;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The pages for gift cards: the list of the cards payers entered at a store's checkouts, and the page of
/// one entry with the two things a person can say about it.
/// </summary>
public sealed class GiftCardPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-card-pages";
    private const string Other = "store-card-pages-other";
    private const string Code = "GCcode-0001-WXYZ";
    private const string Number = "6000100020003000";
    private const string Owner = "owner@example.com";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly string Schema = ExchangePayConstants.DatabaseSchema;
    private static readonly string[] ListNames = ["state", "account", "invoice", "skip", "count"];

    private static string ListPath => $"/plugins/{Store}/exchangepay/gift-cards";

    private static string ProductOf(string exchange) => ExchangeRegistry.Find(exchange)!.GiftCards!.ProductName;

    private static string NameOf(string exchange) => ExchangeRegistry.Find(exchange)!.DisplayName;

    private static UIExchangePayGiftCardsController Page(TestHost host, string store = Store)
    {
        host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = Owner };
        return Pages.Arm(new UIExchangePayGiftCardsController(host.Get<GiftCardPages>(), Cards(host), new PlainLocalizer()), store);
    }

    private static async Task<(GiftCardPageViewModel Model, RenderedView View)> ListAsync(TestHost host, string? state = null, string? account = null,
        string? invoice = null, int skip = 0, int count = 0)
    {
        var controller = Page(host);
        var result = await controller.GiftCards(state, account, invoice, skip, count);
        return (Pages.Model<GiftCardPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayGiftCardsController.GiftCards), result));
    }

    /// <summary>
    /// Opens what an address the page printed leads to. It has to lead to the list on this page, and every
    /// name in it has to be one the page reads: a filter under another name would be dropped unseen.
    /// </summary>
    private static Task<(GiftCardPageViewModel Model, RenderedView View)> OpenAsync(TestHost host, ListAddresses.Address address)
    {
        Assert.Equal(ListPath, address.Path);
        Assert.Equal(GiftCardPages.EntriesFragment, address.Fragment);
        Assert.All(address.Query.Keys, name => Assert.Contains(name, ListNames));
        return ListAsync(host, address.Text("state"), address.Text("account"), address.Text("invoice"), address.Number("skip"), address.Number("count"));
    }

    private static Task<(GiftCardPageViewModel Model, RenderedView View)> PressAsync(TestHost host, RenderedView view, string link) =>
        OpenAsync(host, ListAddresses.Of(view.Attribute(link, "href")));

    private static Task<(GiftCardPageViewModel Model, RenderedView View)> FilterAsync(TestHost host, RenderedView view, params (string Name, string Value)[] changed) =>
        OpenAsync(host, ListAddresses.Sent(view.Part("#GiftCardsFilter"), changed));

    private static async Task<(GiftCardEntryViewModel Model, RenderedView View)> EntryAsync(TestHost host, string entryId)
    {
        var controller = Page(host);
        var result = await controller.GiftCard(entryId);
        return (Pages.Model<GiftCardEntryViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayGiftCardsController.GiftCard), result));
    }

    private static string[] Ids(IEnumerable<GiftCardRowViewModel> rows) => rows.Select(r => r.Id).ToArray();

    /// <summary>
    /// Entries written as rows, the way years of checkouts leave them: number i was entered i minutes after
    /// <paramref name="first"/>, so the one with the highest number is the newest.
    /// </summary>
    private async Task<List<GiftCardRedemptionData>> EntriesAsync(string accountId, string accountKey, int count, DateTimeOffset first,
        GiftCardRedemptionState state, string name, string store = Store, Action<int, GiftCardRedemptionData>? change = null)
    {
        var rows = new List<GiftCardRedemptionData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var at = first.AddMinutes(i);
            var row = new GiftCardRedemptionData
            {
                Id = $"{name}-{i:D5}", StoreId = store, InvoiceId = $"inv-{name}-{i:D5}", AccountId = accountId, AccountKey = accountKey,
                CodeHash = $"hash-{name}-{i:D5}", CodeHint = "WXYZ", State = state, CreatedAt = at, UpdatedAt = at
            };
            change?.Invoke(i, row);
            rows.Add(row);
        }
        db.GiftCardRedemptions.AddRange(rows);
        await db.SaveChangesAsync();
        return rows;
    }

    private Task<List<GiftCardRedemptionData>> EntriesAsync(TestAccount account, int count, DateTimeOffset first, GiftCardRedemptionState state, string name,
        string store = Store, Action<int, GiftCardRedemptionData>? change = null) =>
        EntriesAsync(account.Id, account.AccountKey, count, first, state, name, store, change);

    /// <summary>An entry that waits for a person and knows what its card holds: the card was read before its code was sent, and the answer was lost.</summary>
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

    /// <summary>An entry that waits for a person and does not know what its card holds: the code was sent unseen, and the answer was lost.</summary>
    private async Task<GiftCardRedemptionData> WaitingWithoutMoneyAsync(TestHost host, TestAccount account)
    {
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true, "inv-1", Code, Number);
        await database.ExecuteAsync($"UPDATE \"{Schema}\".\"GiftCardRedemptions\" SET \"ProtectedCode\" = NULL");
        host.Advance(Minute);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Undecided, null, null), (row.State, row.Asset, row.Amount));
        return row;
    }

    private async Task<List<DecisionData>> DecisionsAsync()
    {
        await using var db = database.CreateContext();
        return await db.Decisions.AsNoTracking().OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync();
    }

    /// <summary>What a browser posts from one of the two forms of an entry's page, as the page printed it.</summary>
    private static async Task<(UIExchangePayGiftCardsController Controller, IActionResult Result)> PostAsync(TestHost host, RenderedView view, bool redeemed,
        string? note = null, bool tick = true)
    {
        var form = view.Part(redeemed ? "#SayRedeemed form" : "#SayNotRedeemed form");
        Assert.Equal("post", form.Attribute("method"), ignoreCase: true);
        var entryId = ListAddresses.Of(form.Attribute("action")).Path.Split('/')[^2];
        Assert.Equal($"{ListPath}/{entryId}/{(redeemed ? "redeemed" : "not-redeemed")}", form.Attribute("action"));
        var seen = long.Parse(form.Attribute("input[name=seen]", "value")!, System.Globalization.CultureInfo.InvariantCulture);
        var box = form.Part("input[name=looked]");
        Assert.Equal(("checkbox", "true"), (box.Attribute("type"), box.Attribute("value")));
        Assert.NotNull(box.Attribute("required"));
        var controller = Page(host);
        var result = redeemed
            ? await controller.Redeemed(entryId, seen, tick, note)
            : await controller.NotRedeemed(entryId, seen, tick, note);
        return (controller, result);
    }

    // ---- The list ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_where_no_gift_card_was_entered_is_told_so_and_led_to_its_accounts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var foreign = await AccountAsync(host, Other, ReadFirst);
        // Another store's cards are not this store's.
        await EntriesAsync(foreign, 3, host.Now.AddDays(-1), GiftCardRedemptionState.Undecided, "foreign", Other);

        var (model, view) = await ListAsync(host);

        Assert.False(model.Any);
        Assert.Empty(model.Waiting);
        Assert.Empty(model.Entries);
        Assert.Null(model.Pager);
        Assert.Equal("Gift cards", view.Title);
        Assert.StartsWith("No gift card has been entered at a checkout of this store yet.", view.TextOf("#NoGiftCards"));
        Assert.Equal($"/plugins/{Store}/exchangepay/accounts", view.Attribute("#NoGiftCards a", "href"));
        Assert.False(view.Has("#NeedsYou") || view.Has("#Entries") || view.Has("#GiftCardsFilter") || view.Has("#GiftCardEntries"));
        // The plugin's menu leads here, and says that this is where the reader is.
        Assert.Equal("Gift cards", view.TextOf("#SectionNav a.active"));
        Assert.Equal(ListPath, view.Attribute("#SectionNav a.active", "href"));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task The_list_shows_the_entered_cards_the_newest_first_and_a_page_at_a_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var foreign = await AccountAsync(host, Other, ReadFirst);
        var rows = await EntriesAsync(account, 120, host.Now.AddDays(-2), GiftCardRedemptionState.Redeemed, "made", change: (i, row) =>
        {
            row.Asset = "USDT";
            row.Amount = i + 0.5m;
            row.DepositRowId = "deposit-" + i;
        });
        await EntriesAsync(foreign, 5, host.Now.AddDays(-1), GiftCardRedemptionState.Redeemed, "foreign", Other);
        var newestFirst = rows.Select(r => r.Id).Reverse().ToArray();

        var (model, view) = await ListAsync(host);

        Assert.True(model.Any);
        Assert.Empty(model.Waiting);
        Assert.False(view.Has("#NeedsYou"));
        Assert.Equal(newestFirst.Take(50), Ids(model.Entries));
        Assert.Equal(50, view.Count("#GiftCardEntries tbody tr"));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#EntriesRange"));
        Assert.Equal($"{ListPath}?skip=50#Entries", view.Attribute("#EntriesNext", "href"));
        Assert.False(view.Has("#EntriesPrev"));
        // A row says which invoice, which account, which card, what it held and what became of it, and
        // leads to the page of the entry and to the invoice.
        var first = view.Parts("#GiftCardEntries tbody tr")[0];
        Assert.Equal($"{ListPath}/made-00120", first.Attribute("td.date-col a", "href"));
        Assert.Equal("inv-made-00120", first.TextOf("td:nth-child(2) a"));
        Assert.Equal(account.View.Label, first.TextOf("td:nth-child(3)"));
        Assert.Equal($"{ProductOf(ReadFirst)} …WXYZ", first.TextOf("td:nth-child(4)"));
        Assert.Equal("120.5 USDT", first.TextOf("td:nth-child(5)"));
        Assert.Equal("Redeemed", first.TextOf("td:nth-child(6) .badge"));
        var headings = view.TextsOf("#GiftCardEntries thead th");
        Assert.StartsWith("Entered", headings[0]);
        Assert.Equal(["Invoice", "Account", "Card", "Holds", "State"], headings.Skip(1));
        Assert.Empty(view.DeadEnds);

        // The next page, the last one, and back.
        (model, view) = await PressAsync(host, view, "#EntriesNext");
        Assert.Equal(newestFirst.Skip(50).Take(50), Ids(model.Entries));
        Assert.Equal("51 – 100, Total: 120", view.TextOf("#EntriesRange"));
        (model, view) = await PressAsync(host, view, "#EntriesNext");
        Assert.Equal(newestFirst.Skip(100), Ids(model.Entries));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#EntriesRange"));
        Assert.False(view.Has("#EntriesNext"));
        (model, view) = await PressAsync(host, view, "#EntriesPrev");
        Assert.Equal(newestFirst.Skip(50).Take(50), Ids(model.Entries));
        // In another size, from the same place; the size stays with the filter's form.
        (model, view) = await OpenAsync(host, ListAddresses.Of(view.Parts("#EntriesSizes a").Single(a => a.Text == "100").Attribute("href")));
        Assert.Equal(newestFirst.Skip(50), Ids(model.Entries));
        Assert.Equal("100", view.Attribute("#GiftCardsFilter input[name=count]", "value"));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task The_cards_that_wait_for_a_person_are_named_first_the_oldest_first_and_the_rest_is_led_to()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await EntriesAsync(account, 55, host.Now.AddDays(-3), GiftCardRedemptionState.Undecided, "wait");
        await EntriesAsync(account, 10, host.Now.AddDays(-5), GiftCardRedemptionState.Redeemed, "done");
        await EntriesAsync(account, 2, host.Now.AddDays(-4), GiftCardRedemptionState.Unknown, "asked");

        var (model, view) = await ListAsync(host);

        Assert.Equal(waiting.Take(GiftCardPages.WaitingLength).Select(r => r.Id), Ids(model.Waiting));
        Assert.Equal(5, model.WaitingMore);
        Assert.Equal(50, view.Count("#NeedsYou li"));
        var first = view.Parts("#NeedsYou li")[0];
        Assert.StartsWith($"A {ProductOf(Listed)} ending in WXYZ was entered for invoice inv-wait-00001 on {account.View.Label}. Whether it was redeemed is for you to say.",
            first.Text);
        Assert.Equal(("Look at it", $"{ListPath}/wait-00001"), (first.TextOf("a"), first.Attribute("a", "href")));
        Assert.StartsWith("5 more wait for you. These are the oldest.", view.TextOf("#NeedsYouMore"));
        Assert.Empty(view.DeadEnds);

        // All of them: the list, narrowed to the state, with its number.
        (model, view) = await PressAsync(host, view, "#NeedsYouMore a");
        Assert.Equal(GiftCardRedemptionState.Undecided, model.Filter.State);
        Assert.Equal(waiting.Select(r => r.Id).Reverse().Take(50), Ids(model.Entries));
        Assert.Equal("1 – 50, Total: 55", view.TextOf("#EntriesRange"));
        Assert.Equal("Waits for your decision", view.TextOf("#GiftCardsState option[selected]"));
        Assert.All(view.TextsOf("#GiftCardEntries .badge"), text => Assert.Equal("Waits for your decision", text));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task A_waiting_card_whose_code_is_too_short_to_name_by_its_ending_is_named_without_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        await EntriesAsync(account, 1, host.Now.AddHours(-1), GiftCardRedemptionState.Undecided, "short", change: (_, row) => row.CodeHint = "");

        var (_, view) = await ListAsync(host);

        Assert.StartsWith($"A {ProductOf(Listed)} was entered for invoice inv-short-00001 on {account.View.Label}.", view.TextOf("#NeedsYou li"));
        Assert.Equal(ProductOf(Listed), view.TextOf("#GiftCardEntries tbody td:nth-child(4)"));
    }

    [Fact]
    public async Task The_list_is_narrowed_to_a_state_to_an_account_and_to_an_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var read = await AccountAsync(host, Store, ReadFirst);
        var listed = await AccountAsync(host, Store, Listed);
        // An exchange that redeems no gift cards is not among the accounts to choose from.
        var without = await host.AddAccountAsync(Store, "okx");
        var first = host.Now.AddDays(-2);
        var redeemed = await EntriesAsync(read, 4, first, GiftCardRedemptionState.Redeemed, "a-redeemed");
        var refused = await EntriesAsync(read, 3, first.AddHours(1), GiftCardRedemptionState.Refused, "b-refused", change: (_, row) => row.AtCheck = true);
        var other = await EntriesAsync(listed, 5, first.AddHours(2), GiftCardRedemptionState.Redeemed, "c-listed");
        // Entered for a row of the same exchange account that the store has taken off since.
        var earlier = await EntriesAsync("account-taken-off", read.AccountKey, 2, first.AddHours(3), GiftCardRedemptionState.NotRedeemed, "d-earlier");

        var (model, view) = await ListAsync(host);
        Assert.Equal(14, model.Entries.Count);
        Assert.False(model.Filter.Active);
        Assert.False(view.Has("#GiftCardsClear"));
        Assert.Equal(["Every state", "Waits for your decision", "On its way to the exchange", "Being looked up", "Redeemed", "Turned down", "Not redeemed"],
            view.TextsOf("#GiftCardsState option"));
        Assert.Equal(["Every account", read.View.Label, listed.View.Label], view.TextsOf("#GiftCardsAccount option"));
        Assert.DoesNotContain(without.View.Label, view.TextsOf("#GiftCardsAccount option"));
        Assert.Equal(PayoutPages.GoneAccountText, view.Parts("#GiftCardEntries tbody tr")[0].TextOf("td:nth-child(3)"));

        // A state.
        (model, view) = await FilterAsync(host, view, ("state", "Refused"));
        Assert.Equal(refused.Select(r => r.Id).Reverse(), Ids(model.Entries));
        Assert.All(view.TextsOf("#GiftCardEntries .badge"), text => Assert.Equal("Turned down when the card was read", text));
        Assert.Equal(ListPath + "#Entries", view.Attribute("#GiftCardsClear", "href"));
        // An account: by the exchange account, so the cards entered for its earlier row are found too.
        (model, view) = await FilterAsync(host, view, ("state", ""), ("account", read.Id));
        Assert.Equal([.. earlier.Select(r => r.Id).Reverse(), .. refused.Select(r => r.Id).Reverse(), .. redeemed.Select(r => r.Id).Reverse()],
            Ids(model.Entries));
        Assert.Equal(read.View.Label, view.TextOf("#GiftCardsAccount option[selected]"));
        // Both.
        (model, view) = await FilterAsync(host, view, ("state", "Redeemed"));
        Assert.Equal(redeemed.Select(r => r.Id).Reverse(), Ids(model.Entries));
        (model, view) = await FilterAsync(host, view, ("account", listed.Id));
        Assert.Equal(other.Select(r => r.Id).Reverse(), Ids(model.Entries));
        // An invoice, by its id exactly as it is written.
        (model, view) = await FilterAsync(host, view, ("state", ""), ("account", ""), ("invoice", " inv-b-refused-00002 "));
        Assert.Equal(["b-refused-00002"], Ids(model.Entries));
        Assert.Equal("inv-b-refused-00002", view.Attribute("#GiftCardsInvoice", "value"));
        (model, view) = await FilterAsync(host, view, ("invoice", "inv-b-refused"));
        Assert.Empty(model.Entries);
        Assert.StartsWith("No gift card matches these filters.", view.TextOf("#GiftCardsNoMatch"));
        Assert.False(view.Has("#GiftCardEntries"));
        Assert.Empty(view.DeadEnds);
        // "Clear filters" shows everything again.
        (model, view) = await PressAsync(host, view, "#GiftCardsNoMatch a");
        Assert.Equal(14, model.Entries.Count);
        Assert.False(model.Filter.Active);
    }

    [Theory]
    [InlineData("state", "redeemed")]
    [InlineData("state", "1")]
    [InlineData("state", "Redeemed,Refused")]
    [InlineData("state", "Paid")]
    [InlineData("account", "no-such-account")]
    [InlineData("account", "foreign")]
    [InlineData("account", "without")]
    [InlineData("invoice", "long")]
    [InlineData("invoice", "control")]
    [InlineData("invoice", "   ")]
    public async Task What_an_address_names_that_the_list_cannot_be_narrowed_to_narrows_nothing(string name, string value)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var foreign = await AccountAsync(host, Other, ReadFirst);
        var without = await host.AddAccountAsync(Store, "okx");
        await EntriesAsync(account, 3, host.Now.AddDays(-1), GiftCardRedemptionState.Redeemed, "made");
        await EntriesAsync(account, 2, host.Now.AddDays(-2), GiftCardRedemptionState.Refused, "refused");
        value = value switch { "foreign" => foreign.Id, "without" => without.Id, "long" => new string('i', 129), "control" => "inv\u0001-1", _ => value };

        var (model, view) = await ListAsync(host, name == "state" ? value : null, name == "account" ? value : null, name == "invoice" ? value : null);

        Assert.Equal(5, model.Entries.Count);
        Assert.False(model.Filter.Active);
        Assert.Empty(model.Pager!.Query);
        Assert.False(view.Has("#GiftCardsClear"));
        // The form shows nothing chosen, so sending it again asks for everything.
        Assert.Equal(0, view.Count("#GiftCardsState option[selected]") + view.Count("#GiftCardsAccount option[selected]"));
        Assert.True(string.IsNullOrEmpty(view.Attribute("#GiftCardsInvoice", "value")));
    }

    [Fact]
    public async Task A_page_beyond_the_end_of_the_list_says_so_and_leads_back_to_the_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        await EntriesAsync(account, 3, host.Now.AddDays(-1), GiftCardRedemptionState.Redeemed, "made");

        var (model, view) = await ListAsync(host, skip: 500);

        Assert.Empty(model.Entries);
        Assert.StartsWith("There is no gift card this far back.", view.TextOf("#GiftCardsBeyond"));
        Assert.False(view.Has("#GiftCardsNoMatch") || view.Has("#GiftCardEntries"));
        (model, _) = await PressAsync(host, view, "#GiftCardsBeyond a");
        Assert.Equal(3, model.Entries.Count);
        // A start no list has is the first page.
        Assert.Equal(3, (await ListAsync(host, skip: -7)).Model.Entries.Count);
    }

    // ---- The page of one entry --------------------------------------------------------------------

    [Fact]
    public async Task The_page_of_a_card_that_waits_and_whose_money_is_known_offers_both_decisions_and_says_what_redeemed_writes()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);

        var (model, view) = await EntryAsync(host, waiting.Id);

        Assert.True(model.Waits);
        Assert.True(model.KnowsMoney);
        Assert.False(model.Refreshes);
        Assert.Equal(waiting.UpdatedAt.UtcTicks, model.Seen);
        Assert.Equal($"{ProductOf(ReadFirst)} for invoice inv-1", view.Title);
        Assert.Equal("Waits for your decision", view.TextOf("#GiftCardState"));
        Assert.Contains(GiftCardPages.UndecidedSentence, view.TextOf("#GiftCardSentence"), StringComparison.Ordinal);
        Assert.Equal(waiting.Detail, view.TextOf("#GiftCardDetail"));
        var facts = view.TextOf("#GiftCardFacts");
        Assert.Contains($"{account.View.Label} ({NameOf(ReadFirst)})", facts, StringComparison.Ordinal);
        Assert.Contains("ends in WXYZ", view.TextOf("#GiftCardCode"), StringComparison.Ordinal);
        Assert.Equal(Number, model.Number);
        Assert.Contains(Number, facts, StringComparison.Ordinal);
        Assert.Equal("25 USDT", view.TextOf("#GiftCardHolds"));
        // The card was read by its number, which settled it without one lookup in the exchange's lists.
        Assert.Equal((0, false), (model.Lookups, view.Has("#GiftCardLookups")));
        Assert.DoesNotContain(Code, view.Html, StringComparison.Ordinal);
        Assert.False(view.Has("#GiftCardDeposit"));
        // "Redeemed" says what it will write, and each form carries the entry as the page showed it.
        Assert.StartsWith("The card was read before its code was sent: it holds 25 USDT.", view.TextOf("#RedeemedWrites"));
        Assert.False(view.Has("#RedeemedWritesNothing"));
        Assert.Equal($"{NameOf(ReadFirst)} redeemed the code", view.TextOf("#SayRedeemed .card-title"));
        Assert.Equal($"I have looked at the account at {NameOf(ReadFirst)}. It redeemed this code.", view.TextOf("label[for=RedeemedLooked]"));
        Assert.Equal($"I have looked at the account at {NameOf(ReadFirst)}. It did not redeem this code.", view.TextOf("label[for=NotRedeemedLooked]"));
        Assert.Equal($"{ListPath}/{waiting.Id}/redeemed", view.Attribute("#SayRedeemed form", "action"));
        Assert.Equal($"{ListPath}/{waiting.Id}/not-redeemed", view.Attribute("#SayNotRedeemed form", "action"));
        Assert.All(view.Parts("input[name=seen]"), seen => Assert.Equal(waiting.UpdatedAt.UtcTicks.ToString(), seen.Attribute("value")));
        Assert.Equal(2, view.Count("input[name=seen]"));
        Assert.Equal(DecisionText.NoteLength.ToString(), view.Attribute("#RedeemedNote", "maxlength"));
        Assert.False(view.Has("#Decisions") || view.Has("#Refreshing"));
        Assert.DoesNotContain("http-equiv", view.Section("PageHeadContent") ?? "", StringComparison.Ordinal);
        Assert.Equal(ListPath, view.Attribute(".breadcrumb a", "href"));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task Saying_on_the_page_that_the_exchange_redeemed_a_card_whose_money_is_known_pays_the_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        var (_, view) = await EntryAsync(host, waiting.Id);
        host.Advance(Minute);

        var (controller, result) = await PostAsync(host, view, redeemed: true, note: "Seen in the history.");

        var back = Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal((Store, waiting.Id), (back.RouteValues!["storeId"], back.RouteValues["entryId"]));
        Assert.Equal(UIExchangePayGiftCardsController.CreditedText, Pages.StatusText(controller));
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Redeemed, row.State);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m, "USDT"), (payment.InvoiceId, payment.Amount, payment.Asset));
        // The decision is written in the name of the person who is signed in.
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((Pages.UserId, GiftCardPayments.RedeemedAction, row.Id, "Seen in the history."),
            (decision.UserId, decision.Action, decision.GiftCardId, decision.Note));

        // The page then shows what became of it, who said so, and where the money is.
        var (model, after) = await EntryAsync(host, waiting.Id);
        Assert.False(model.Waits);
        Assert.Equal("Redeemed", after.TextOf("#GiftCardState"));
        Assert.Contains(GiftCardPages.RedeemedSentence, after.TextOf("#GiftCardSentence"), StringComparison.Ordinal);
        Assert.False(after.Has("#SayRedeemed") || after.Has("#SayNotRedeemed") || after.Has("input[name=seen]"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits/{row.DepositRowId}", after.Attribute("#GiftCardDeposit", "href"));
        var said = after.TextOf("#Decisions li");
        Assert.Contains($"The gift card was redeemed, {Owner}", said, StringComparison.Ordinal);
        Assert.EndsWith("Seen in the history.", said, StringComparison.Ordinal);
        Assert.Empty(after.DeadEnds);
    }

    [Fact]
    public async Task Saying_that_the_exchange_redeemed_a_card_whose_money_is_not_known_closes_the_entry_and_the_page_says_that_nothing_was_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        var waiting = await WaitingWithoutMoneyAsync(host, account);
        var (model, view) = await EntryAsync(host, waiting.Id);
        // Before: the page says that the decision will write no money.
        Assert.False(model.KnowsMoney);
        Assert.StartsWith("What the card held is not known here", view.TextOf("#RedeemedWritesNothing"));
        Assert.False(view.Has("#RedeemedWrites"));
        Assert.Equal("Not known here", view.TextOf("#GiftCardHolds"));

        var (controller, result) = await PostAsync(host, view, redeemed: true);

        Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(UIExchangePayGiftCardsController.UnwrittenText, Pages.StatusText(controller));
        Assert.Empty(host.Payments.Added);
        Assert.Empty(await host.AllDepositsAsync());
        var (_, after) = await EntryAsync(host, waiting.Id);
        Assert.Equal("Redeemed, nothing written", after.TextOf("#GiftCardState"));
        Assert.Contains(GiftCardPages.RedeemedUnwrittenSentence, after.TextOf("#GiftCardSentence"), StringComparison.Ordinal);
        Assert.Equal(GiftCardPayments.SaidRedeemedUnwrittenText, after.TextOf("#GiftCardDetail"));
        Assert.Contains("The gift card was redeemed, nothing written", after.TextOf("#Decisions li"), StringComparison.Ordinal);
        Assert.False(after.Has("#GiftCardDeposit") || after.Has("#SayRedeemed"));
        // The list names it the same way.
        Assert.Equal("Redeemed, nothing written", (await ListAsync(host)).View.TextOf("#GiftCardEntries .badge"));
    }

    [Fact]
    public async Task Saying_that_the_exchange_redeemed_a_card_for_an_invoice_that_cannot_take_it_says_that_the_money_waits_among_the_deposits()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        host.Payments.UnavailableInvoices.Add("inv-1");
        var (_, view) = await EntryAsync(host, waiting.Id);

        var (controller, result) = await PostAsync(host, view, redeemed: true);

        Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(UIExchangePayGiftCardsController.KeptText, Pages.StatusText(controller));
        Assert.Empty(host.Payments.Added);
        Assert.Single(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task Saying_on_the_page_that_the_exchange_did_not_redeem_a_card_closes_the_entry_and_frees_its_code()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        var (_, view) = await EntryAsync(host, waiting.Id);

        var (controller, result) = await PostAsync(host, view, redeemed: false, note: "Nothing in the account.");

        var back = Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(waiting.Id, back.RouteValues!["entryId"]);
        Assert.Equal(UIExchangePayGiftCardsController.NotRedeemedText, Pages.StatusText(controller));
        Assert.Equal(GiftCardRedemptionState.NotRedeemed, (await RowAsync(host)).State);
        Assert.Empty(host.Payments.Added);
        Assert.Empty(await host.AllDepositsAsync());
        var (_, after) = await EntryAsync(host, waiting.Id);
        Assert.Equal("Not redeemed", after.TextOf("#GiftCardState"));
        Assert.Contains(GiftCardPages.NotRedeemedSentence, after.TextOf("#GiftCardSentence"), StringComparison.Ordinal);
        Assert.Contains($"The gift card was not redeemed, {Owner}", after.TextOf("#Decisions li"), StringComparison.Ordinal);
        Assert.False(after.Has("#SayRedeemed") || after.Has("#SayNotRedeemed"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_decision_without_its_box_ticked_is_refused_with_the_reason_and_changes_nothing(bool redeemed)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        var (_, view) = await EntryAsync(host, waiting.Id);

        var (controller, result) = await PostAsync(host, view, redeemed, tick: false);

        Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(GiftCardPayments.LookFirstText, Pages.StatusText(controller));
        Assert.Equal((GiftCardRedemptionState.Undecided, waiting.UpdatedAt), ((await RowAsync(host)).State, (await RowAsync(host)).UpdatedAt));
        Assert.Empty(await DecisionsAsync());
        Assert.Empty(host.Payments.Added);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(long.MaxValue)]
    public async Task A_decision_about_an_entry_as_no_page_showed_it_is_refused_and_changes_nothing(long seen)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        // 1 stands for the entry as an older page showed it.
        if (seen == 1)
            seen = waiting.UpdatedAt.UtcTicks - 10;
        var controller = Page(host);

        var result = await controller.Redeemed(waiting.Id, seen, looked: true, note: null);

        Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(GiftCardPayments.EntryChangedText, Pages.StatusText(controller));
        Assert.Equal(GiftCardRedemptionState.Undecided, (await RowAsync(host)).State);
        Assert.Empty(await DecisionsAsync());
        Assert.Empty(host.Payments.Added);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_decision_by_somebody_who_is_not_signed_in_as_a_person_is_forbidden(bool redeemed)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var waiting = await WaitingWithMoneyAsync(host, account);
        var controller = Page(host);
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());

        var result = redeemed
            ? await controller.Redeemed(waiting.Id, waiting.UpdatedAt.UtcTicks, looked: true, note: null)
            : await controller.NotRedeemed(waiting.Id, waiting.UpdatedAt.UtcTicks, looked: true, note: null);

        Assert.IsType<ForbidResult>(result);
        Assert.Equal(GiftCardRedemptionState.Undecided, (await RowAsync(host)).State);
        Assert.Empty(await DecisionsAsync());
    }

    [Fact]
    public async Task Another_store_s_card_has_no_page_in_this_store_and_takes_no_decision_from_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var foreign = await AccountAsync(host, Other, Listed);
        var theirs = Assert.Single(await EntriesAsync(foreign, 1, host.Now.AddHours(-1), GiftCardRedemptionState.Undecided, "theirs", Other));
        var controller = Page(host);

        Assert.IsType<NotFoundResult>(await controller.GiftCard(theirs.Id));
        Assert.IsType<NotFoundResult>(await controller.GiftCard("no-such-entry"));
        Assert.IsType<NotFoundResult>(await controller.GiftCard(" "));
        var result = await controller.Redeemed(theirs.Id, theirs.UpdatedAt.UtcTicks, looked: true, note: null);

        Pages.Redirect(result, nameof(UIExchangePayGiftCardsController.GiftCard));
        Assert.Equal(SettlementDecisions.NotThisStoreText, Pages.StatusText(controller));
        Assert.Equal(GiftCardRedemptionState.Undecided, (await RowAsync(host)).State);
        Assert.Empty(await DecisionsAsync());
        // In its own store it has its page.
        var own = Page(host, Other);
        Assert.Equal(theirs.Id, Pages.Model<GiftCardEntryViewModel>(await own.GiftCard(theirs.Id)).Id);
    }

    [Fact]
    public async Task The_page_of_a_card_whose_outcome_is_being_looked_up_loads_itself_again_and_offers_no_decision()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        await LoseAnswerAsync(host, account, Listed, redeemed: true, "inv-1", Code, Number);
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Unknown, row.State);

        var (model, view) = await EntryAsync(host, row.Id);

        Assert.True(model.Refreshes);
        Assert.False(model.Waits);
        Assert.Equal(row.NextLookupAt, model.NextLookupAt);
        Assert.Equal("Being looked up", view.TextOf("#GiftCardState"));
        Assert.Contains(GiftCardPages.UnknownSentence, view.TextOf("#GiftCardSentence"), StringComparison.Ordinal);
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"10\"", view.Section("PageHeadContent"), StringComparison.Ordinal);
        Assert.True(view.Has("#Refreshing"));
        Assert.Contains("Next lookup", view.TextOf("#GiftCardFacts"), StringComparison.Ordinal);
        Assert.False(view.Has("#SayRedeemed") || view.Has("#SayNotRedeemed") || view.Has("input[name=seen]"));
        Assert.Empty(view.DeadEnds);
    }

    [Theory]
    [InlineData(GiftCardRedemptionState.Sending, false, false, GiftCardPages.SendingStateText, GiftCardPages.SendingSentence, true)]
    [InlineData(GiftCardRedemptionState.Unknown, false, false, GiftCardPages.UnknownStateText, GiftCardPages.UnknownSentence, true)]
    [InlineData(GiftCardRedemptionState.Undecided, false, false, GiftCardPages.UndecidedStateText, GiftCardPages.UndecidedSentence, false)]
    [InlineData(GiftCardRedemptionState.Redeemed, false, true, GiftCardPages.RedeemedStateText, GiftCardPages.RedeemedSentence, false)]
    [InlineData(GiftCardRedemptionState.Redeemed, false, false, GiftCardPages.RedeemedUnwrittenStateText, GiftCardPages.RedeemedUnwrittenSentence, false)]
    [InlineData(GiftCardRedemptionState.Refused, false, false, GiftCardPages.RefusedStateText, GiftCardPages.RefusedSentence, false)]
    [InlineData(GiftCardRedemptionState.Refused, true, false, GiftCardPages.RefusedAtCheckStateText, GiftCardPages.RefusedAtCheckSentence, false)]
    [InlineData(GiftCardRedemptionState.NotRedeemed, false, false, GiftCardPages.NotRedeemedStateText, GiftCardPages.NotRedeemedSentence, false)]
    public async Task Each_outcome_of_an_entry_has_its_word_and_its_sentence_and_only_one_that_waits_takes_a_decision(GiftCardRedemptionState state, bool atCheck,
        bool written, string word, string sentence, bool refreshes)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var row = Assert.Single(await EntriesAsync(account, 1, host.Now.AddHours(-1), state, "one", change: (_, entry) =>
        {
            entry.AtCheck = atCheck;
            entry.DepositRowId = written ? "deposit-1" : null;
            // A time to look up next that an ended entry would have left behind is not shown.
            entry.NextLookupAt = host.Now.AddMinutes(5);
            entry.Lookups = 3;
        }));

        var (model, view) = await EntryAsync(host, row.Id);

        Assert.Equal((word, sentence), (model.StateText, model.Sentence));
        Assert.Equal(word, view.TextOf("#GiftCardState"));
        Assert.Equal((state == GiftCardRedemptionState.Undecided, refreshes), (model.Waits, model.Refreshes));
        Assert.Equal(model.Waits, view.Has("#SayRedeemed") && view.Has("#SayNotRedeemed"));
        Assert.Equal(model.Waits ? 2 : 0, view.Count("input[name=seen]"));
        Assert.Equal(refreshes, view.Has("#Refreshing"));
        Assert.Equal(state == GiftCardRedemptionState.Unknown, model.NextLookupAt is not null);
        Assert.Equal(state == GiftCardRedemptionState.Unknown, view.TextOf("#GiftCardFacts").Contains("Next lookup", StringComparison.Ordinal));
        Assert.Equal("3", view.TextOf("#GiftCardLookups"));
        Assert.Equal(word, (await ListAsync(host)).Model.Entries.Single().StateText);
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task A_card_entered_for_an_account_the_store_no_longer_has_keeps_its_page_and_its_decision_writes_no_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        await AccountAsync(host, Store, Listed);
        var row = Assert.Single(await EntriesAsync("account-taken-off", ReadFirst + ":gone", 1, host.Now.AddHours(-1), GiftCardRedemptionState.Undecided, "gone",
            change: (_, entry) =>
            {
                entry.Asset = "USDT";
                entry.Amount = 25m;
            }));

        var (model, view) = await EntryAsync(host, row.Id);

        Assert.Null(model.AccountId);
        Assert.False(model.KnowsMoney);
        Assert.Contains($"{PayoutPages.GoneAccountText} ({NameOf(ReadFirst)})", view.TextOf("#GiftCardFacts"), StringComparison.Ordinal);
        Assert.Equal($"{ProductOf(ReadFirst)} for invoice inv-gone-00001", view.Title);
        Assert.Equal("25 USDT", view.TextOf("#GiftCardHolds"));
        Assert.True(view.Has("#RedeemedWritesNothing"));
        Assert.False(view.Has("#RedeemedWrites"));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task The_decisions_of_an_entry_are_listed_in_their_order_and_one_by_somebody_who_left_the_store_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var row = Assert.Single(await EntriesAsync(account, 1, host.Now.AddHours(-3), GiftCardRedemptionState.Undecided, "one"));
        var sibling = Assert.Single(await EntriesAsync(account, 1, host.Now.AddHours(-3), GiftCardRedemptionState.Undecided, "two"));
        await using (var db = database.CreateContext())
        {
            DecisionData Decision(string id, string store, string user, string action, string? entry, int minutes, string note = "") => new()
            {
                Id = id, StoreId = store, UserId = user, At = host.Now.AddMinutes(minutes), Action = action, GiftCardId = entry, Details = "{}", Note = note
            };
            db.Decisions.AddRange(
                Decision("d-2", Store, "user-who-left", GiftCardPayments.RedeemedUnwrittenAction, row.Id, -10),
                Decision("d-1", Store, Pages.UserId, GiftCardPayments.NotRedeemedAction, row.Id, -60, "First look."),
                // None of these is about this entry of this store.
                Decision("d-3", Store, Pages.UserId, GiftCardPayments.RedeemedAction, sibling.Id, -5),
                Decision("d-4", Other, Pages.UserId, GiftCardPayments.RedeemedAction, row.Id, -4),
                Decision("d-5", Store, Pages.UserId, SettlementDecisions.PauseAction, null, -3));
            await db.SaveChangesAsync();
        }

        var (model, view) = await EntryAsync(host, row.Id);

        Assert.Equal(new[] { ("The gift card was not redeemed", Owner, "First look."), ("The gift card was redeemed, nothing written", SettlementOverview.UnknownUserText, "") },
            model.Decisions.Select(d => (d.Action, d.Who, d.Note)).ToArray());
        Assert.Equal(2, view.Count("#Decisions li"));
        Assert.Contains($"The gift card was not redeemed, {Owner}", view.TextsOf("#Decisions li")[0], StringComparison.Ordinal);
        Assert.Contains("First look.", view.TextsOf("#Decisions li")[0], StringComparison.Ordinal);
        Assert.Contains(SettlementOverview.UnknownUserText, view.TextsOf("#Decisions li")[1], StringComparison.Ordinal);
    }

    // ---- The dashboard ----------------------------------------------------------------------------

    private static async Task<RenderedView> DashboardAsync(TestHost host, string store)
    {
        using var renderer = new ViewRenderer(services => services.AddSingleton(host.Get<StoreDashboard>()));
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["storeId"] = store;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-dashboard")], "Test"));
        return await renderer.RenderOnAsync(http, typeof(UIStoresController), nameof(UIStoresController.Dashboard), "/Views/Shared/ExchangePay/DashboardBox.cshtml",
            new StoreDashboardViewModel { StoreId = store, StoreName = "A store", CryptoCode = "BTC" });
    }

    [Fact]
    public async Task The_dashboard_counts_the_cards_that_wait_for_a_person_and_shows_the_number_only_where_one_does()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        var foreign = await AccountAsync(host, Other, ReadFirst);
        await EntriesAsync(account, 4, host.Now.AddDays(-1), GiftCardRedemptionState.Redeemed, "done");
        await EntriesAsync(account, 1, host.Now.AddDays(-1), GiftCardRedemptionState.Unknown, "asked");
        await EntriesAsync(foreign, 3, host.Now.AddDays(-1), GiftCardRedemptionState.Undecided, "foreign", Other);

        // Nothing of this store waits: the box is as it was before gift cards.
        var box = await host.Get<StoreDashboard>().ReadAsync(Store);
        Assert.NotNull(box);
        Assert.Equal((0, 0), (box.GiftCardsWaiting, box.Waiting));
        Assert.False((await DashboardAsync(host, Store)).Has("#ExchangePayDashboard-GiftCards"));

        await EntriesAsync(account, 2, host.Now.AddHours(-2), GiftCardRedemptionState.Undecided, "wait");
        box = await host.Get<StoreDashboard>().ReadAsync(Store);
        Assert.NotNull(box);
        Assert.Equal((2, 2), (box.GiftCardsWaiting, box.Waiting));
        var view = await DashboardAsync(host, Store);
        Assert.Equal("Gift cards that wait for your decision", view.TextOf("#ExchangePayDashboard-GiftCards h6"));
        Assert.Equal(("2", ListPath + "?state=Undecided"),
            (view.TextOf("#ExchangePayDashboard-GiftCards a.h3"), view.Attribute("#ExchangePayDashboard-GiftCards a.h3", "href")));
        Assert.Empty(view.DeadEnds);
        // The number is the number of the list it leads to.
        var (model, _) = await ListAsync(host, state: "Undecided");
        Assert.Equal(2, model.Entries.Count);
        Assert.Equal(2, model.Waiting.Count);
    }

    [Fact]
    public async Task A_store_whose_account_is_gone_and_whose_card_still_waits_is_shown_the_box()
    {
        await using var host = await TestHost.CreateAsync(database);
        await EntriesAsync("account-taken-off", ReadFirst + ":gone", 1, host.Now.AddHours(-1), GiftCardRedemptionState.Undecided, "gone");

        var box = await host.Get<StoreDashboard>().ReadAsync(Store);

        Assert.NotNull(box);
        Assert.Equal((0, 1, true), (box.Accounts, box.GiftCardsWaiting, box.Shown));
    }
}
