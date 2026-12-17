using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The two lists of the payout withdrawals that are paged through on request: every withdrawal that waits
/// for a person, and the withdrawals that have not ended, narrowed to a state and an asset.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    /// <summary>Makes a row one the exchange gave no answer for, and whose payout BTCPay Server cancelled meanwhile: it waits for a decision and shows a difference.</summary>
    private static Action<int, PayoutWithdrawalData> NoAnswerAndCancelled(DateTimeOffset now, TimeSpan ago) => (i, row) =>
    {
        NoAnswer(now, ago)(i, row);
        row.SyncedState = PayoutWithdrawals.CancelledMark;
    };

    [Fact]
    public async Task Every_withdrawal_that_needs_a_person_is_paged_through_the_decisions_first_then_what_nobody_noted()
    {
        var setup = await SetupAsync();
        var now = setup.Host.Time.Now;
        // 60 withdrawals without an answer for ten minutes, 2 older ones that also show a difference, 60
        // duplicates nobody noted, and others that need nobody.
        var deciding = await WithdrawalsAsync(setup, 60, now, NoAnswer(now, TimeSpan.FromMinutes(10)), name: "ask");
        var both = await WithdrawalsAsync(setup, 2, now, NoAnswerAndCancelled(now, TimeSpan.FromMinutes(20)), name: "both");
        var unnoted = await WithdrawalsAsync(setup, 60, now.AddDays(-30), (_, row) => row.State = PayoutWithdrawalState.Duplicate, name: "dup");
        await WithdrawalsAsync(setup, 20, now.AddDays(-20));
        await WithdrawalsAsync(setup, 4, now, NoAnswer(now, TimeSpan.FromMinutes(2)), name: "young");
        // A row that waits for a decision and shows a difference is listed once, among the decisions.
        Assert.Equal(2, await database.ScalarAsync<long>($"SELECT count(*) FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'both-%' AND \"Unnoted\""));
        string[] expected = [.. both.Select(r => r.Id), .. deciding.Select(r => r.Id), .. unnoted.Select(r => r.Id)];
        Assert.Equal(122, expected.Length);

        // The page of all withdrawals names the first fifty and leads to the rest.
        var (model, view) = await ListAsync(setup);
        Assert.Equal(expected.Take(50), Ids(model.NeedsYou));
        Assert.Equal(72, model.NeedsYouMore);
        Assert.False(model.ShowsNeeds);
        Assert.StartsWith("72 more need you. These are the oldest.", view.TextOf("#NeedsYouMore"));
        Assert.Equal("Page through all of them", view.TextOf("#NeedsYouMore a"));
        Assert.Equal($"{ListPath}?show=needs#NeedsYou", view.Attribute("#NeedsYouMore a", "href"));
        Assert.False(view.Has("#NeedsYouPager") || view.Has("#PayoutsBackFromNeeds"));
        Assert.Empty(view.DeadEnds);

        // All of them, a page at a time, in the same order, with their exact number.
        (model, view) = await PressAsync(setup, view, "#NeedsYouMore a", PayoutPages.NeedsFragment);
        Assert.True(model.ShowsNeeds);
        Assert.False(model.ShowsOpen);
        Assert.Equal(expected.Take(50), Ids(model.NeedsYou));
        Assert.Equal(0, model.NeedsYouMore);
        Assert.All(model.NeedsYou, row => Assert.True(row.NeedsPerson));
        Assert.Equal(50, view.Count("#NeedsYou li"));
        Assert.Equal(50, view.Count("#NeedsYou li a"));
        Assert.Equal("1 – 50, Total: 122", view.TextOf("#NeedsYouRange"));
        Assert.Equal($"{ListPath}?show=needs&skip=50#NeedsYou", view.Attribute("#NeedsYouNext", "href"));
        Assert.Equal(["50", "100"], view.TextsOf("#NeedsYouSizes a"));
        // Nothing else of the list is on this page; one link leads back to it.
        Assert.False(view.Has("#NeedsYouMore") || view.Has("#Open") || view.Has("#Ended") || view.Has("#PayoutsFilter") || view.Has("#PayoutsOpenFilter"));
        Assert.Equal(ListPath, view.Attribute("#PayoutsBackFromNeeds", "href"));
        Assert.Empty(view.DeadEnds);
        // The second page starts among the decisions and is filled up with what nobody noted.
        (model, view) = await PressAsync(setup, view, "#NeedsYouNext", PayoutPages.NeedsFragment);
        Assert.Equal(expected.Skip(50).Take(50), Ids(model.NeedsYou));
        Assert.Equal(12, model.NeedsYou.Count(row => row.State == PayoutWithdrawalState.Unknown));
        Assert.Equal("51 – 100, Total: 122", view.TextOf("#NeedsYouRange"));
        // The third starts among those.
        (model, view) = await PressAsync(setup, view, "#NeedsYouNext", PayoutPages.NeedsFragment);
        Assert.Equal(expected.Skip(100), Ids(model.NeedsYou));
        Assert.Equal("101 – 122, Total: 122", view.TextOf("#NeedsYouRange"));
        Assert.False(view.Has("#NeedsYouNext"));
        Assert.Equal($"{ListPath}?show=needs&skip=50#NeedsYou", view.Attribute("#NeedsYouPrev", "href"));
        (model, view) = await PressAsync(setup, view, "#NeedsYouPrev", PayoutPages.NeedsFragment);
        Assert.Equal(expected.Skip(50).Take(50), Ids(model.NeedsYou));
        // In another size, from the same place.
        (model, view) = await OpenAsync(setup, ListAddresses.Of(view.Parts("#NeedsYouSizes a").Single(a => a.Text == "100").Attribute("href")), PayoutPages.NeedsFragment);
        Assert.Equal(expected.Skip(50), Ids(model.NeedsYou));
        Assert.Equal("51 – 122, Total: 122", view.TextOf("#NeedsYouRange"));
        // A page that starts at the first one nobody noted, and one that starts further on.
        (model, _) = await ListAsync(setup, show: "needs", skip: 62, count: 100);
        Assert.Equal(unnoted.Select(r => r.Id), Ids(model.NeedsYou));
        (model, _) = await ListAsync(setup, show: "needs", skip: 70, count: 100);
        Assert.Equal(unnoted.Skip(8).Select(r => r.Id), Ids(model.NeedsYou));

        // Four are on their way: the page loads itself again as the page it is.
        (model, view) = await ListAsync(setup, show: "needs", skip: 100);
        Assert.True(model.Refreshes);
        var again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal(new Dictionary<string, string> { ["show"] = "needs", ["skip"] = "100" }.OrderBy(pair => pair.Key), again.Address.Query.OrderBy(pair => pair.Key));
        var (reloaded, _) = await OpenAsync(setup, again.Address, part: "");
        Assert.True(reloaded.ShowsNeeds);
        Assert.Equal(Ids(model.NeedsYou), Ids(reloaded.NeedsYou));

        // Beyond the last one the page says so and leads back.
        (model, view) = await ListAsync(setup, show: "needs", skip: 500);
        Assert.Empty(model.NeedsYou);
        Assert.Contains("There is no withdrawal this far back.", view.TextOf("#NeedsYouBeyond"));
        Assert.Equal("Total: 122", view.TextOf("#NeedsYouRange"));
        Assert.False(view.Has("#NeedsYouNone"));
        Assert.Empty(view.DeadEnds);
        (model, view) = await PressAsync(setup, view, "#NeedsYouBeyond a", PayoutPages.NeedsFragment);
        Assert.Equal(expected.Take(50), Ids(model.NeedsYou));
        var (back, backView) = await OpenAsync(setup, ListAddresses.Of(view.Attribute("#PayoutsBackFromNeeds", "href")), part: "");
        Assert.False(back.ShowsNeeds);
        Assert.Equal(72, back.NeedsYouMore);
        Assert.True(backView.Has("#Ended"));

        // Without the decisions the page starts with what nobody noted.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'ask-%' OR \"Id\" LIKE 'both-%'");
        (model, view) = await ListAsync(setup, show: "needs");
        Assert.Equal(unnoted.Take(50).Select(r => r.Id), Ids(model.NeedsYou));
        Assert.Equal("1 – 50, Total: 60", view.TextOf("#NeedsYouRange"));

        // Once nothing needs a person the page says so, with the way back.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PayoutWithdrawals\" WHERE \"Id\" LIKE 'dup-%'");
        (model, view) = await ListAsync(setup, show: "needs");
        Assert.True(model.ShowsNeeds);
        Assert.Empty(model.NeedsYou);
        Assert.Equal("No withdrawal needs you.", view.TextOf("#NeedsYouNone"));
        Assert.False(view.Has("#NeedsYouBeyond"));
        Assert.Equal(ListPath, view.Attribute("#PayoutsBackFromNeeds", "href"));
        Assert.Empty(view.DeadEnds);
        // A store without any payout withdrawal is asked nothing, whatever list the address names.
        var none = await setup.Host.Get<PayoutPages>().ReadListAsync("store-without-payouts", new PayoutListQuery(Show: "needs"));
        Assert.False(none.Any || none.ShowsNeeds);
    }

    /// <summary>120 withdrawals that have not ended, in three states and two assets, and three that ended, one of them in an asset of its own.</summary>
    private async Task<List<PayoutWithdrawalData>> MixedOpenAsync(Setup setup)
    {
        var open = await WithdrawalsAsync(setup, 120, Day(10), (i, row) =>
        {
            NotEnded(row);
            row.State = i % 5 == 0 ? PayoutWithdrawalState.Created : i % 3 == 0 ? PayoutWithdrawalState.Sending : PayoutWithdrawalState.Queued;
            row.Asset = i % 4 == 0 ? "USDC" : "USDT";
        }, name: "open");
        await WithdrawalsAsync(setup, 3, Day(9), (i, row) => row.Asset = i == 1 ? "BTC" : "USDT");
        return open;
    }

    [Fact]
    public async Task The_withdrawals_that_have_not_ended_are_narrowed_to_a_state_and_to_an_asset_alone_and_together()
    {
        var setup = await SetupAsync();
        var open = await MixedOpenAsync(setup);
        string[] Of(Func<PayoutWithdrawalData, bool> which) => open.Where(which).Select(r => r.Id).ToArray();
        static bool Waits(PayoutWithdrawalData row) => row.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued;

        // Not narrowed: every one, with the form that narrows them and nothing to clear.
        var (model, view) = await ListAsync(setup, show: "open");
        Assert.False(model.OpenFilter.Active);
        Assert.Equal(open.Take(50).Select(r => r.Id), Ids(model.Open));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#OpenRange"));
        // One choice for a withdrawal that waits to be sent, whether it was only written or is in the queue.
        Assert.Equal(["", "Queued", "Sending", "Accepted", "Unknown"], view.Parts("#PayoutsOpenState option").Select(o => o.Attribute("value")));
        Assert.Equal(["Every state", "Waits to be sent", "Being sent", "Accepted by the exchange", "No answer"], view.TextsOf("#PayoutsOpenState option"));
        // Every asset the store paid out, also one that no open withdrawal has.
        Assert.Equal(["Every asset", "BTC", "USDC", "USDT"], view.TextsOf("#PayoutsOpenAsset option"));
        Assert.False(view.Has("#PayoutsOpenClear") || view.Has("#PayoutsOpenFilter option[selected]"));
        Assert.Empty(view.DeadEnds);

        // A state.
        (model, view) = await ListAsync(setup, show: "open", state: "Sending");
        Assert.Equal(PayoutWithdrawalState.Sending, model.OpenFilter.State);
        Assert.Equal(Of(r => r.State == PayoutWithdrawalState.Sending), Ids(model.Open));
        Assert.Equal(32, model.Open.Count);
        // They fit on one page, so there is nothing to page through.
        Assert.False(view.Has("#OpenPager"));
        Assert.Equal("Being sent", view.TextOf("#PayoutsOpenState option[selected]"));
        // The two states that read "Waits to be sent", together.
        (model, view) = await ListAsync(setup, show: "open", state: "Queued");
        Assert.Equal(Of(Waits).Take(50), Ids(model.Open));
        Assert.Contains(model.Open, row => row.State == PayoutWithdrawalState.Created);
        Assert.Contains(model.Open, row => row.State == PayoutWithdrawalState.Queued);
        Assert.Equal("1 – 50, Total: 88", view.TextOf("#OpenRange"));
        // An asset.
        (model, view) = await ListAsync(setup, show: "open", asset: "USDC");
        Assert.Equal("USDC", model.OpenFilter.Asset);
        Assert.Equal(Of(r => r.Asset == "USDC"), Ids(model.Open));
        Assert.Equal(30, model.Open.Count);
        Assert.False(view.Has("#OpenPager"));
        Assert.Equal("USDC", view.TextOf("#PayoutsOpenAsset option[selected]"));
        // Both.
        (model, view) = await ListAsync(setup, show: "open", state: "Queued", asset: "USDC");
        Assert.Equal(Of(r => Waits(r) && r.Asset == "USDC"), Ids(model.Open));
        Assert.InRange(model.Open.Count, 1, 29);
        Assert.False(view.Has("#OpenPager"));
        Assert.Empty(view.DeadEnds);

        // What needs a person is counted the same whatever the list is narrowed to, and the ended ones stay away.
        Assert.Empty(model.NeedsYou);
        Assert.Empty(model.Ended);
        Assert.True(model.ShowsOpen);

        // An asset no open withdrawal has: the page says so and offers to clear, with the form still there.
        (model, view) = await ListAsync(setup, show: "open", asset: "BTC");
        Assert.Empty(model.Open);
        Assert.Contains("No withdrawal that has not ended matches these filters.", view.TextOf("#PayoutsOpenNoMatch"));
        Assert.Equal($"{ListPath}?show=open#Open", view.Attribute("#PayoutsOpenNoMatch a", "href"));
        Assert.True(view.Has("#PayoutsOpenFilter"));
        Assert.False(view.Has("#PayoutsOpenEmpty") || view.Has("#PayoutsOpenBeyond") || view.Has("#OpenPager"));
        Assert.Empty(view.DeadEnds);
        // A page beyond the end of a narrowed list leads back to its first page, narrowed the same.
        (model, view) = await ListAsync(setup, show: "open", state: "Sending", skip: 50);
        Assert.Empty(model.Open);
        Assert.Contains("There is no withdrawal this far back.", view.TextOf("#PayoutsOpenBeyond"));
        Assert.Equal($"{ListPath}?show=open&state=Sending#Open", view.Attribute("#PayoutsOpenBeyond a", "href"));
    }

    [Theory]
    [InlineData("Completed", null)]
    [InlineData("Created", null)]
    [InlineData("queued", null)]
    [InlineData("1", null)]
    [InlineData("nonsense", "ETH")]
    [InlineData(null, "usdc")]
    public async Task What_the_address_asks_of_the_open_withdrawals_and_cannot_be_read_narrows_nothing(string? state, string? asset)
    {
        var setup = await SetupAsync();
        await MixedOpenAsync(setup);

        var (model, view) = await ListAsync(setup, show: "open", state: state, asset: asset);
        Assert.True(model.ShowsOpen);
        Assert.False(model.OpenFilter.Active);
        Assert.Equal(50, model.Open.Count);
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#OpenRange"));
        // Nothing of it is written into a link again.
        Assert.Equal($"{ListPath}?show=open&skip=50#Open", view.Attribute("#OpenNext", "href"));
        Assert.False(view.Has("#PayoutsOpenClear"));
    }

    [Theory]
    [InlineData("NEEDS")]
    [InlineData("Needs")]
    [InlineData("OPEN")]
    [InlineData("Open")]
    [InlineData("ended")]
    public async Task A_word_for_the_view_that_the_page_s_own_links_do_not_write_shows_the_whole_page(string show)
    {
        var setup = await SetupAsync();
        var now = setup.Host.Time.Now;
        var asking = await WithdrawalsAsync(setup, 3, now, NoAnswer(now, TimeSpan.FromMinutes(10)), name: "ask");
        await MixedOpenAsync(setup);

        // The page writes the two words in lower case into its links, and an address is read as it stands:
        // a view has one address, so a link somebody kept and the page's own link never differ by case.
        var (model, view) = await ListAsync(setup, show: show);
        Assert.False(model.ShowsNeeds || model.ShowsOpen);
        Assert.Equal(asking.Select(r => r.Id), Ids(model.NeedsYou));
        Assert.True(view.Has("#NeedsYou") && view.Has("#Open") && view.Has("#PayoutsFilter"));
        Assert.False(view.Has("#PayoutsBackFromNeeds") || view.Has("#NeedsYouPager") || view.Has("#PayoutsOpenFilter"));
        // The word is not written into a link again.
        Assert.DoesNotContain(view.Parts("a[href]"), link => link.Attribute("href")!.Contains("show=" + show, StringComparison.Ordinal));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task The_links_and_the_form_of_the_open_withdrawals_carry_their_filters_and_stay_with_that_list()
    {
        var setup = await SetupAsync();
        var open = await MixedOpenAsync(setup);
        var waiting = open.Where(r => r.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued).Select(r => r.Id).ToArray();
        var waitingUsdt = open.Where(r => r.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued && r.Asset == "USDT").Select(r => r.Id).ToArray();
        Assert.InRange(waitingUsdt.Length, 51, 87);

        var (model, view) = await ListAsync(setup, show: "open", state: "Queued", asset: "USDT");
        Assert.Equal(waitingUsdt.Take(50), Ids(model.Open));
        var next = ListAddresses.Of(view.Attribute("#OpenNext", "href"));
        Assert.Equal(
            new Dictionary<string, string> { ["show"] = "open", ["state"] = "Queued", ["asset"] = "USDT", ["skip"] = "50" }.OrderBy(pair => pair.Key),
            next.Query.OrderBy(pair => pair.Key));
        (model, view) = await OpenAsync(setup, next, PayoutPages.OpenFragment);
        Assert.Equal(waitingUsdt.Skip(50), Ids(model.Open));
        var prev = ListAddresses.Of(view.Attribute("#OpenPrev", "href"));
        Assert.Equal(next.Query.Where(pair => pair.Key != "skip").OrderBy(pair => pair.Key), prev.Query.OrderBy(pair => pair.Key));
        Assert.All(view.Parts("#OpenSizes a"), size =>
        {
            var address = ListAddresses.Of(size.Attribute("href"));
            Assert.Equal(("open", "Queued", "USDT", 50), (address.Text("show"), address.Text("state"), address.Text("asset"), address.Number("skip")));
        });
        // The page loads itself again narrowed the same, on the same page.
        var again = Assert.NotNull(ListAddresses.Refresh(view));
        Assert.Equal(next.Query.OrderBy(pair => pair.Key), again.Address.Query.OrderBy(pair => pair.Key));

        // The form shows what the list is narrowed to. Sent as it is, it asks for the same list from its
        // first page; it names the list, so the answer is not the ended withdrawals.
        var form = view.Part("#PayoutsOpenFilter");
        Assert.Equal("Waits to be sent", form.TextOf("#PayoutsOpenState option[selected]"));
        Assert.Equal("USDT", form.TextOf("#PayoutsOpenAsset option[selected]"));
        var same = ListAddresses.Sent(form);
        Assert.Equal(prev.Query.OrderBy(pair => pair.Key), same.Query.OrderBy(pair => pair.Key));
        Assert.Equal(PayoutPages.OpenFragment, same.Fragment);
        // Sent with another asset it keeps the state.
        (model, view) = await OpenAsync(setup, ListAddresses.Sent(form, ("asset", "USDC")), PayoutPages.OpenFragment);
        Assert.True(model.ShowsOpen);
        Assert.Equal(0, model.Pager!.Skip);
        Assert.Equal(waiting.Except(waitingUsdt), Ids(model.Open));
        // Sent with every state it keeps the asset.
        (model, view) = await OpenAsync(setup, ListAddresses.Sent(form, ("state", "")), PayoutPages.OpenFragment);
        Assert.Equal((null, "USDT"), (model.OpenFilter.State, model.OpenFilter.Asset));
        Assert.Equal("1 – 50, Total: 90", view.TextOf("#OpenRange"));

        // "Clear filters" drops both, stays with the open withdrawals and keeps the size of the page.
        (model, view) = await ListAsync(setup, show: "open", state: "Queued", count: 100);
        Assert.Equal(88, model.Open.Count);
        Assert.Equal($"{ListPath}?show=open&count=100#Open", view.Attribute("#PayoutsOpenClear", "href"));
        Assert.Equal(
            new Dictionary<string, string> { ["show"] = "open", ["state"] = "Queued", ["asset"] = "", ["count"] = "100" }.OrderBy(pair => pair.Key),
            ListAddresses.Sent(view.Part("#PayoutsOpenFilter")).Query.OrderBy(pair => pair.Key));
        (model, view) = await PressAsync(setup, view, "#PayoutsOpenClear", PayoutPages.OpenFragment);
        Assert.True(model.ShowsOpen);
        Assert.False(model.OpenFilter.Active);
        Assert.Equal(100, model.Open.Count);
        Assert.Equal("1 – 100, Total: 120", view.TextOf("#OpenRange"));
        Assert.False(view.Has("#PayoutsOpenClear"));

        // The same words narrow the ended withdrawals only by what is theirs: a state of an open withdrawal narrows nothing there.
        (model, view) = await ListAsync(setup, state: "Queued", asset: "USDT");
        Assert.False(model.ShowsOpen);
        Assert.Equal((null, "USDT"), (model.Filter.State, model.Filter.Asset));
        Assert.Equal(2, model.Ended.Count);
        Assert.False(view.Has("#PayoutsOpenFilter"));
    }
}
