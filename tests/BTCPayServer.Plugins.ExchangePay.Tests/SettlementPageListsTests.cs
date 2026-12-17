using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The lists of the page "Settlement" beside the ended runs: the pools, the main account's addresses and
/// the runs that have not ended. Each is narrowed and paged alone and leaves the others where they are, and
/// "Needs you" names the first of each kind and leads to the rest.
/// </summary>
public sealed partial class SettlementPagesTests
{
    private static readonly System.Reflection.MethodInfo PageAction =
        typeof(UIExchangePaySettlementController).GetMethod(nameof(UIExchangePaySettlementController.Settlement))!;

    /// <summary>
    /// Opens what an address the page printed leads to, the way the server does: each name of the address
    /// goes to the parameter of the same name. A name the page does not read fails the test, because a
    /// filter under such a name would be dropped unseen.
    /// </summary>
    private static async Task<(SettlementPageViewModel Model, RenderedView View)> FollowAsync(TestHost host, ListAddresses.Address address,
        string? fragment = null)
    {
        Assert.Equal(ListPath, address.Path);
        if (fragment is not null)
            Assert.Equal(fragment, address.Fragment);
        var parameters = PageAction.GetParameters();
        Assert.All(address.Query.Keys, name => Assert.Contains(parameters, p => p.Name == name));
        var arguments = parameters.Select(p => address.Query.TryGetValue(p.Name!, out var value)
            ? p.ParameterType == typeof(int) ? int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0 : value
            : p.DefaultValue).ToArray();
        var controller = Controller(host);
        var result = await (Task<IActionResult>)PageAction.Invoke(controller, arguments)!;
        return (Pages.Model<SettlementPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
    }

    private static Task<(SettlementPageViewModel Model, RenderedView View)> FollowAsync(TestHost host, string query, string? fragment = null) =>
        FollowAsync(host, ListAddresses.Of(ListPath + query), fragment);

    private static Task<(SettlementPageViewModel Model, RenderedView View)> PressOnAsync(TestHost host, RenderedView view, string link, string fragment) =>
        FollowAsync(host, ListAddresses.Of(view.Attribute(link, "href")), fragment);

    private static Dictionary<string, string> Carried(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);

    private static void SameQuery(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual) =>
        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal), actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));

    /// <summary>Pools written as rows: pool number i is of the asset "A" and its number, on the account of the setup.</summary>
    private async Task<List<SettlementPoolData>> PoolsAsync(Setup setup, int count, Action<int, SettlementPoolData>? change = null)
    {
        var pools = new List<SettlementPoolData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var pool = new SettlementPoolData
            {
                Id = $"pool-{i:D3}", StoreId = Store, AccountKey = setup.Account.AccountKey, Asset = $"A{i:D3}", UpdatedAt = Day(1)
            };
            change?.Invoke(i, pool);
            db.SettlementPools.Add(pool);
            pools.Add(pool);
        }
        await db.SaveChangesAsync();
        return pools;
    }

    /// <summary>Runs that have not ended, written as rows: run number i started i minutes into the 20th and waits to start.</summary>
    private async Task<List<SettlementRunData>> OpenRunsAsync(Setup setup, int count, Action<int, SettlementRunData>? change = null)
    {
        var runs = new List<SettlementRunData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var at = Day(20).AddMinutes(i);
            var run = new SettlementRunData
            {
                Id = $"open-{i:D3}", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey,
                HoldKey = setup.Account.AccountKey, Kind = SettlementRunKind.Convert, Asset = "USDT", TargetAsset = "USDC", PoolId = $"pool-open-{i:D3}",
                Amount = i, ReservedAmount = i, State = SettlementRunState.Ready, CreatedAt = at, UpdatedAt = at
            };
            change?.Invoke(i, run);
            db.SettlementRuns.Add(run);
            runs.Add(run);
        }
        await db.SaveChangesAsync();
        return runs;
    }

    /// <summary>Addresses in use, written as rows: address number i is of the asset "A" and its number, proven long ago.</summary>
    private async Task<List<SettlementDestinationData>> DestinationsAsync(int count, Action<int, SettlementDestinationData>? change = null)
    {
        var destinations = new List<SettlementDestinationData>();
        await using var db = database.CreateContext();
        for (var i = 1; i <= count; i++)
        {
            var destination = new SettlementDestinationData
            {
                Id = $"dest-{i:D3}", StoreId = Store, MainAccountId = "main-gone", MainAccountKey = "main-key", Asset = $"A{i:D3}", NetworkId = "tron",
                Chain = "TRX", Address = $"TAddress{i:D3}", ReadAt = Day(1), ConfirmedAt = Day(1), ConfirmedBy = Pages.UserId, ProvenAt = Day(2)
            };
            change?.Invoke(i, destination);
            db.SettlementDestinations.Add(destination);
            destinations.Add(destination);
        }
        await db.SaveChangesAsync();
        return destinations;
    }

    private static string[] PoolIds(SettlementPageViewModel model) => model.Pools.Select(p => p.Id).ToArray();

    private static string[] DestinationIds(SettlementPageViewModel model) => model.Destinations.Select(d => d.Id).ToArray();

    // ---- The address ---------------------------------------------------------------------------------

    [Fact]
    public void The_page_reads_every_name_its_lists_write_into_an_address_and_no_other()
    {
        var read = PageAction.GetParameters().Select(p => p.Name!).ToArray();
        Assert.Equal(SettlementListNames.All.Order(StringComparer.Ordinal), read.Order(StringComparer.Ordinal));
        Assert.Equal(read.Length, read.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // Every one of them can be left out: the plain address is the whole page from its first rows.
        Assert.All(PageAction.GetParameters(), p => Assert.True(p.HasDefaultValue, p.Name));
    }

    [Theory]
    [InlineData(0, 50, 0, 0)]
    [InlineData(0, 50, 120, 0)]
    [InlineData(50, 50, 120, 50)]
    [InlineData(100, 50, 120, 100)]
    // Beyond the last row: the start of the last page, and never an empty page.
    [InlineData(150, 50, 120, 100)]
    [InlineData(10_000, 50, 100, 50)]
    [InlineData(500, 100, 101, 100)]
    [InlineData(-5, 50, 120, 0)]
    [InlineData(70, 50, 0, 0)]
    public void A_list_that_was_read_whole_starts_no_further_than_its_last_page(int skip, int size, int total, int start)
    {
        Assert.Equal(start, ListPagerViewModel.StartOfWhole(skip, size, total));
        var pager = ListPagerViewModel.OfWhole("C", "A", Store, "Part", "partSkip", "partCount", skip, size, total,
            new Dictionary<string, string>(), new Dictionary<string, string>());
        Assert.Equal((start, Math.Clamp(total - start, 0, size), total, start + size < total), (pager.Skip, pager.Shown, pager.Total, pager.HasNext));
        Assert.False(pager.BeyondEnd);
    }

    [Fact]
    public void The_links_of_a_list_write_its_own_names_and_keep_what_the_other_lists_of_the_page_have()
    {
        var pager = ListPagerViewModel.OfWhole("C", "A", Store, "Part", "partSkip", "partCount", 100, 100, 450,
            Carried(("partShow", "needs")), Carried(("skip", "50"), ("state", "Failed"), ("otherCount", "250")));

        SameQuery(Carried(("partShow", "needs"), ("partSkip", "200"), ("partCount", "100"), ("skip", "50"), ("state", "Failed"), ("otherCount", "250")),
            pager.Values(200, 100));
        // The first page and the usual size are not written: the plain address is the first page.
        SameQuery(Carried(("partShow", "needs"), ("skip", "50"), ("state", "Failed"), ("otherCount", "250")), pager.Values(0, 50));
        // Without its filters the list keeps its size, and the others keep everything.
        SameQuery(Carried(("partCount", "100"), ("skip", "50"), ("state", "Failed"), ("otherCount", "250")), pager.Cleared());
    }

    // ---- The pools -----------------------------------------------------------------------------------

    [Fact]
    public async Task The_pools_come_a_page_at_a_time_and_the_pager_leads_through_all_of_them_and_back()
    {
        await using var setup = await SetupAsync();
        var pools = await PoolsAsync(setup, 120);
        string[] Expected(int skip, int take) => pools.Skip(skip).Take(take).Select(p => p.Id).ToArray();

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(Expected(0, 50), PoolIds(model));
        Assert.Equal(50, view.Count("#PoolsTable tbody tr"));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#PoolsRange"));
        Assert.False(view.Has("#PoolsPrev"));
        Assert.Equal($"{ListPath}?poolSkip=50#Pools", view.Attribute("#PoolsNext", "href"));
        Assert.Equal(["50", "100"], view.TextsOf("#PoolsSizes a"));
        Assert.True(view.Has("h3#Pools"));
        Assert.Empty(view.DeadEnds);

        (model, view) = await PressOnAsync(setup.Host, view, "#PoolsNext", "Pools");
        Assert.Equal(Expected(50, 50), PoolIds(model));
        Assert.Equal("51 – 100, Total: 120", view.TextOf("#PoolsRange"));
        (model, view) = await PressOnAsync(setup.Host, view, "#PoolsNext", "Pools");
        Assert.Equal(Expected(100, 20), PoolIds(model));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#PoolsRange"));
        Assert.False(view.Has("#PoolsNext"));
        (model, view) = await PressOnAsync(setup.Host, view, "#PoolsPrev", "Pools");
        Assert.Equal(Expected(50, 50), PoolIds(model));
        Assert.Equal($"{ListPath}#Pools", view.Attribute("#PoolsPrev", "href"));

        // A larger page, from the place the reader is at.
        var larger = view.Parts("#PoolsSizes a").Single(a => a.Text == "100");
        SameQuery(Carried(("poolSkip", "50"), ("poolCount", "100")), ListAddresses.Of(larger.Attribute("href")).Query);
        (model, view) = await FollowAsync(setup.Host, "?poolCount=100");
        Assert.Equal(Expected(0, 100), PoolIds(model));
        Assert.Equal("1 – 100, Total: 120", view.TextOf("#PoolsRange"));
        Assert.Equal("100", view.TextOf("#PoolsSizes .active"));

        // A page beyond the last pool is the last page: pools leave the list while a person looks at it.
        (model, view) = await FollowAsync(setup.Host, "?poolSkip=5000");
        Assert.Equal(Expected(100, 20), PoolIds(model));
        Assert.Equal("101 – 120, Total: 120", view.TextOf("#PoolsRange"));
        // A size the list does not offer is the usual one.
        (model, _) = await FollowAsync(setup.Host, "?poolCount=7");
        Assert.Equal(Expected(0, 50), PoolIds(model));
    }

    [Fact]
    public async Task A_store_with_a_few_pools_sees_them_all_and_no_pager_and_a_store_with_one_no_filter()
    {
        await using var setup = await SetupAsync();
        await PoolsAsync(setup, 1);
        var (model, view) = await ListAsync(setup.Host);
        Assert.Single(model.Pools);
        Assert.False(view.Has("#PoolFilter"));
        Assert.False(view.Has("#PoolsPager"));

        await PoolsAsync(setup, 3, (i, pool) => (pool.Id, pool.Asset) = ($"more-{i}", $"B00{i}"));
        (model, view) = await ListAsync(setup.Host);
        Assert.Equal(4, model.Pools.Count);
        Assert.False(view.Has("#PoolsPager"));
        // One account has the pools: there is no account to choose. The assets are there to choose among.
        Assert.True(view.Has("#PoolFilter"));
        Assert.False(view.Has("#PoolAccount"));
        Assert.Equal(["Every asset", "A001", "B001", "B002", "B003"], view.TextsOf("#PoolAsset option"));
        Assert.Equal(["Every pool", "Pools with something in them", "Pools that need you"], view.TextsOf("#PoolShow option"));
        Assert.False(view.Has("#PoolClear"));
        Assert.False(view.Has("#PoolFilter option[selected]"));
    }

    [Fact]
    public async Task Each_filter_narrows_the_pools_alone_and_together_with_the_others()
    {
        await using var setup = await SetupAsync();
        var second = await setup.Host.AddAccountAsync(Store, label: "Second account");
        // Ten pools on the first account: the 2nd and 3rd hold something, the 4th has an amount missing,
        // the 5th stopped after three failed runs. Three on the second account, one of them of an asset
        // the first has too, and that one is reserved.
        await PoolsAsync(setup, 10, (i, pool) =>
        {
            pool.Available = i == 2 ? 5m : 0m;
            pool.Reserved = i == 3 ? 2m : 0m;
            pool.Shortfall = i == 4 ? 1m : 0m;
            pool.FailedRuns = i == 5 ? SettlementRuns.FailedRunsToStop : 0;
        });
        await PoolsAsync(setup, 3, (i, pool) =>
        {
            pool.Id = $"second-{i}";
            pool.AccountKey = second.AccountKey;
            pool.Asset = i == 1 ? "A002" : $"B00{i}";
            pool.Reserved = i == 1 ? 7m : 0m;
        });

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(13, model.Pools.Count);
        Assert.Equal((13, false), (model.PoolFilter.Of, model.PoolFilter.Active));
        // The accounts that have a pool, by their labels, and the assets a pool is of.
        Assert.Equal(new[] { "Every account", setup.Account.View.Label, "Second account" }.Order(StringComparer.Ordinal),
            view.TextsOf("#PoolAccount option").Order(StringComparer.Ordinal));
        // Ten assets on the first account and two more on the second, each named once, after "Every asset".
        Assert.Equal(13, view.Count("#PoolAsset option"));

        async Task<string[]> Narrowed(string query, bool cleared = true)
        {
            var (narrowed, narrowedView) = await FollowAsync(setup.Host, query);
            Assert.Equal(13, narrowed.PoolFilter.Of);
            Assert.Equal(cleared, narrowedView.Has("#PoolClear"));
            return PoolIds(narrowed).Order(StringComparer.Ordinal).ToArray();
        }

        Assert.Equal(["second-1", "second-2", "second-3"], await Narrowed($"?poolAccount={second.Id}"));
        Assert.Equal(["pool-002", "second-1"], await Narrowed("?poolAsset=A002"));
        // The case of a word and the spaces around it do not count.
        Assert.Equal(["pool-002", "second-1"], await Narrowed("?poolAsset=%20a002%20"));
        Assert.Equal(["pool-002", "pool-003", "pool-004", "second-1"], await Narrowed("?poolShow=funds"));
        Assert.Equal(["pool-004", "pool-005"], await Narrowed("?poolShow=needs"));
        Assert.Equal(["pool-004", "pool-005"], await Narrowed("?poolShow=NEEDS"));
        Assert.Equal(["second-1"], await Narrowed($"?poolAccount={second.Id}&poolShow=funds"));
        Assert.Equal(["second-1"], await Narrowed($"?poolAccount={second.Id}&poolAsset=A002&poolShow=funds"));
        Assert.Equal(["pool-002"], await Narrowed($"?poolAccount={setup.Account.Id}&poolAsset=A002"));

        // What names no account with a pool, no asset of a pool and none of the list's words narrows nothing
        // and is not shown back.
        Assert.Equal(13, (await Narrowed("?poolAccount=nobody&poolAsset=ZZZ&poolShow=everything", cleared: false)).Length);
        (model, view) = await FollowAsync(setup.Host, "?poolAccount=nobody&poolAsset=ZZZ&poolShow=everything");
        Assert.False(model.PoolFilter.Active);
        Assert.False(view.Has("#PoolFilter option[selected]"));
        Assert.All(view.Parts("#PoolsSizes a, #HistorySizes a"), a => Assert.DoesNotContain("nobody", a.Attribute("href")));

        // The form shows what the list is narrowed to, and sent as it is asks for the same list.
        (model, view) = await FollowAsync(setup.Host, $"?poolAccount={second.Id}&poolAsset=a002&poolShow=funds");
        var form = view.Part("#PoolFilter");
        Assert.Equal(("Second account", "A002", "Pools with something in them"),
            (form.TextOf("#PoolAccount option[selected]"), form.TextOf("#PoolAsset option[selected]"), form.TextOf("#PoolShow option[selected]")));
        SameQuery(Carried(("poolAccount", second.Id), ("poolAsset", "A002"), ("poolShow", "funds")), ListAddresses.Sent(form).Query);
        Assert.Equal("Pools", ListAddresses.Sent(form).Fragment);
        // Sent with another choice, it shows that choice and keeps the others.
        (model, view) = await FollowAsync(setup.Host, ListAddresses.Sent(form, ("poolShow", "")), "Pools");
        Assert.Equal(["second-1"], PoolIds(model));
        Assert.Equal((second.Id, "A002", null), (model.PoolFilter.Account, model.PoolFilter.Asset, model.PoolFilter.Show));

        // Filters no pool matches say so and offer to clear them, and the page still says nothing false
        // about a store whose payments were never counted.
        (model, view) = await FollowAsync(setup.Host, $"?poolAccount={second.Id}&poolShow=needs");
        Assert.Empty(model.Pools);
        Assert.False(view.Has("#PoolsTable"));
        Assert.False(view.Has("#NoPools"));
        Assert.StartsWith("No pool matches these filters.", view.TextOf("#PoolsEmpty"));
        Assert.Equal($"{ListPath}#Pools", view.Attribute("#PoolsEmpty a", "href"));
        Assert.Equal($"{ListPath}#Pools", view.Attribute("#PoolClear", "href"));
        Assert.Empty(view.DeadEnds);
    }

    [Fact]
    public async Task The_pools_of_one_account_are_paged_among_themselves_and_an_account_without_a_pool_narrows_nothing()
    {
        await using var setup = await SetupAsync();
        var second = await setup.Host.AddAccountAsync(Store, label: "Second account");
        var without = await setup.Host.AddAccountAsync(Store, label: "Third account");
        // 120 pools on the first account and three on the second; the third account holds none.
        var pools = await PoolsAsync(setup, 120);
        await PoolsAsync(setup, 3, (i, pool) => (pool.Id, pool.AccountKey) = ($"second-{i}", second.AccountKey));
        await OpenRunsAsync(setup, 60);

        var (model, view) = await FollowAsync(setup.Host, $"?poolAccount={setup.Account.Id}");
        Assert.Equal(pools.Take(50).Select(p => p.Id), PoolIds(model));
        Assert.Equal("1 – 50, Total: 120", view.TextOf("#PoolsRange"));
        // The account goes with every link of the page: the next pools, the sizes, and the links of the list below.
        SameQuery(Carried(("poolAccount", setup.Account.Id), ("poolSkip", "50")), ListAddresses.Of(view.Attribute("#PoolsNext", "href")).Query);
        Assert.All(new[] { "#PoolsSizes a", "#OpenSizes a" }, links =>
        {
            Assert.NotEmpty(view.Parts(links));
            Assert.All(view.Parts(links), size => Assert.Equal(setup.Account.Id, ListAddresses.Of(size.Attribute("href")).Text("poolAccount")));
        });
        (model, view) = await PressOnAsync(setup.Host, view, "#PoolsNext", "Pools");
        Assert.Equal(pools.Skip(50).Take(50).Select(p => p.Id), PoolIds(model));
        Assert.Equal((setup.Account.Id, "51 – 100, Total: 120"), (model.PoolFilter.Account, view.TextOf("#PoolsRange")));
        (model, view) = await PressOnAsync(setup.Host, view, "#PoolsNext", "Pools");
        Assert.Equal(pools.Skip(100).Select(p => p.Id), PoolIds(model));
        Assert.Equal(setup.Account.Id, model.PoolFilter.Account);
        Assert.False(view.Has("#PoolsNext"));

        // An account of the store that holds no pool is not among the choices. Named in the address all the
        // same, it narrows nothing and is not shown back, like a name no account has.
        (model, view) = await FollowAsync(setup.Host, $"?poolAccount={without.Id}");
        Assert.Equal((123, null, false), (model.PoolFilter.Of, model.PoolFilter.Account, model.PoolFilter.Active));
        Assert.Equal("1 – 50, Total: 123", view.TextOf("#PoolsRange"));
        Assert.DoesNotContain("Third account", view.TextsOf("#PoolAccount option"));
        Assert.False(view.Has("#PoolFilter option[selected]"));
        Assert.False(view.Has("#PoolClear"));
        Assert.All(view.Parts("#PoolsNext, #PoolsSizes a, #OpenSizes a"), a => Assert.DoesNotContain(without.Id, a.Attribute("href")));
    }

    // ---- The runs that have not ended ----------------------------------------------------------------

    [Fact]
    public async Task The_runs_that_have_not_ended_come_a_page_at_a_time_the_oldest_first_and_are_narrowed_to_a_state()
    {
        await using var setup = await SetupAsync();
        // 70 runs: every seventh waits for a person, every other one of the rest runs, the others wait to start.
        var runs = await OpenRunsAsync(setup, 70, (i, run) =>
            run.State = i % 7 == 0 ? SettlementRunState.NeedsPerson : i % 2 == 0 ? SettlementRunState.Running : SettlementRunState.Ready);
        string[] Of(SettlementRunState state) => runs.Where(r => r.State == state).Select(r => r.Id).ToArray();

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(runs.Take(50).Select(r => r.Id), Ids(model.OpenRuns));
        Assert.Equal("1 – 50, Total: 70", view.TextOf("#OpenRange"));
        Assert.Equal($"{ListPath}?openSkip=50#Open", view.Attribute("#OpenNext", "href"));
        Assert.Equal(["Every state", "Waits for approval", "Ready", "Running", "Needs you"], view.TextsOf("#OpenState option"));
        Assert.True(view.Has("div#Open #OpenRuns"));
        Assert.Empty(view.DeadEnds);

        (model, view) = await PressOnAsync(setup.Host, view, "#OpenNext", "Open");
        Assert.Equal(runs.Skip(50).Select(r => r.Id), Ids(model.OpenRuns));
        Assert.Equal("51 – 70, Total: 70", view.TextOf("#OpenRange"));
        Assert.False(view.Has("#OpenNext"));
        Assert.Equal($"{ListPath}#Open", view.Attribute("#OpenPrev", "href"));

        // Narrowed to a state, by the form.
        (model, view) = await FollowAsync(setup.Host, ListAddresses.Sent(view.Part("#OpenFilter"), ("openState", "NeedsPerson")), "Open");
        Assert.Equal(Of(SettlementRunState.NeedsPerson), Ids(model.OpenRuns));
        Assert.Equal((SettlementRunState.NeedsPerson, 70), (model.OpenFilter.State, model.OpenFilter.Of));
        Assert.Equal("Needs you", view.TextOf("#OpenState option[selected]"));
        Assert.Equal($"{ListPath}#Open", view.Attribute("#OpenClear", "href"));
        // The form has no field for the page: a changed filter starts at the first row.
        SameQuery(Carried(("openState", "NeedsPerson")), ListAddresses.Sent(view.Part("#OpenFilter")).Query);

        (model, view) = await FollowAsync(setup.Host, "?openState=Running&openSkip=50");
        // 30 runs run: a start beyond them is the start of their last page.
        Assert.Equal(Of(SettlementRunState.Running), Ids(model.OpenRuns));
        Assert.Equal(0, model.OpenPager!.Skip);

        // A state no open run is in says so and offers to clear the filter; the ended runs' states are no
        // states of this list, and neither is a number or a name in another case.
        (model, view) = await FollowAsync(setup.Host, "?openState=AwaitingApproval");
        Assert.Empty(model.OpenRuns);
        Assert.False(view.Has("#OpenRuns"));
        Assert.False(view.Has("#NoRuns"));
        Assert.StartsWith("No run that has not ended is in this state.", view.TextOf("#OpenEmpty"));
        Assert.Equal($"{ListPath}#Open", view.Attribute("#OpenEmpty a", "href"));
        foreach (var unread in new[] { "Done", "3", "needsperson", "Ready,Running" })
        {
            (model, view) = await FollowAsync(setup.Host, $"?openState={unread}");
            Assert.Null(model.OpenFilter.State);
            Assert.Equal(50, model.OpenRuns.Count);
            Assert.False(view.Has("#OpenClear"));
        }
    }

    [Fact]
    public async Task A_store_with_one_open_run_sees_it_without_a_filter_and_without_a_heading_of_its_own()
    {
        await using var setup = await SetupAsync();
        await OpenRunsAsync(setup, 1);
        var (model, view) = await ListAsync(setup.Host);
        Assert.Single(model.OpenRuns);
        Assert.True(view.Has("#OpenRuns"));
        Assert.False(view.Has("#OpenFilter"));
        Assert.False(view.Has("#OpenPager"));
        Assert.DoesNotContain("Not ended", view.TextsOf("h4"));

        await OpenRunsAsync(setup, 1, (_, run) => (run.Id, run.PoolId) = ("open-second", "pool-open-second"));
        (_, view) = await ListAsync(setup.Host);
        Assert.True(view.Has("#OpenFilter"));
        Assert.Contains("Not ended", view.TextsOf("h4"));
    }

    [Fact]
    public async Task The_steps_and_the_holds_of_the_open_runs_are_read_for_the_page_that_is_shown_and_for_what_needs_a_person()
    {
        var recording = new RecordingDatabase(database);
        await using var setup = await SetupAsync(recording: recording);
        // 130 runs, each with a step; the 3rd, the 60th and the 125th wait for a person.
        var runs = await OpenRunsAsync(setup, 130, (i, run) => run.State = i is 3 or 60 or 125 ? SettlementRunState.NeedsPerson : SettlementRunState.Running);
        await using (var db = database.CreateContext())
        {
            foreach (var run in runs)
            {
                db.SettlementSteps.Add(new SettlementStepData
                {
                    Id = "step-" + run.Id, RunId = run.Id, Seq = 1, Kind = SettlementStepKind.Sell, ClientId = "client-" + run.Id, Asset = "USDT",
                    Amount = run.Amount, Market = "USDT/USDC", State = SettlementStepState.Accepted, RequestedAt = run.CreatedAt
                });
            }
            await db.SaveChangesAsync();
        }

        recording.Clear();
        var (model, _) = await FollowAsync(setup.Host, "?openSkip=50");
        var shown = Ids(model.OpenRuns);
        Assert.Equal(runs.Skip(50).Take(50).Select(r => r.Id), shown);
        Assert.Equal(["open-003", "open-060", "open-125"], model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Run).Select(n => n.RunId));
        // What a row says comes from its own step, on the page and in "Needs you".
        Assert.All(model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Run), n => Assert.Contains("has not reported the end of this order", n.Sentence));

        var expected = shown.Append("open-003").Append("open-125").Order(StringComparer.Ordinal).ToArray();
        var steps = Assert.Single(recording.Sent, s => s.Text.Contains("\"SettlementSteps\""));
        Assert.Equal(expected, IdsSent(steps).Order(StringComparer.Ordinal));
        var decisions = Assert.Single(recording.Sent, s => s.Text.Contains("\"ExchangePayDecisions\""));
        Assert.Equal(expected, IdsSent(decisions).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_steps_are_read_for_the_runs_needs_you_names_and_not_for_the_ones_it_only_counts()
    {
        var recording = new RecordingDatabase(database);
        await using var setup = await SetupAsync(recording: recording);
        var cap = SettlementPageViewModel.NeedsYouLength;
        // 80 runs have not ended and the oldest 25 wait for a person; the page shows the 51st to the 80th.
        var runs = await OpenRunsAsync(setup, 80, (i, run) => run.State = i <= 25 ? SettlementRunState.NeedsPerson : SettlementRunState.Running);

        recording.Clear();
        var (model, _) = await FollowAsync(setup.Host, "?openSkip=50");
        var shown = Ids(model.OpenRuns);
        Assert.Equal(runs.Skip(50).Select(r => r.Id), shown);
        var named = model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Run).Select(n => n.RunId).OfType<string>().ToArray();
        Assert.Equal(runs.Take(cap).Select(r => r.Id), named);
        Assert.Equal(5, Assert.Single(model.MoreNeedsYou, more => more.Kind == NeedsYouKind.Run).Count);

        // The five that are only counted are told on their own page of the list: nothing of them is read here.
        var expected = shown.Concat(named).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(30 + cap, expected.Length);
        var steps = Assert.Single(recording.Sent, s => s.Text.Contains("\"SettlementSteps\""));
        Assert.Equal(expected, IdsSent(steps).Order(StringComparer.Ordinal));
        var decisions = Assert.Single(recording.Sent, s => s.Text.Contains("\"ExchangePayDecisions\""));
        Assert.Equal(expected, IdsSent(decisions).Order(StringComparer.Ordinal));
    }

    /// <summary>The ids a statement was sent with: the one list among its parameters.</summary>
    private static string[] IdsSent(SentStatement statement) =>
        Assert.Single(statement.Parameters.Select(p => p.Value).OfType<IEnumerable<string>>()).ToArray();

    // ---- The addresses -------------------------------------------------------------------------------

    [Fact]
    public async Task The_addresses_come_a_page_at_a_time_and_are_narrowed_to_an_asset_and_to_those_that_need_you()
    {
        await using var setup = await SetupAsync();
        // 70 addresses; the exchange showed another address for the 4th and the 66th.
        var destinations = await DestinationsAsync(70, (i, destination) =>
        {
            if (i is 4 or 66)
                destination.SuspendedAt = Day(3);
        });
        string[] Expected(int skip, int take) => destinations.Skip(skip).Take(take).Select(d => d.Id).ToArray();

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(Expected(0, 50), DestinationIds(model));
        Assert.Equal(50, view.Count("#DestinationsTable tbody tr"));
        Assert.Equal("1 – 50, Total: 70", view.TextOf("#DestinationsRange"));
        Assert.Equal($"{ListPath}?destSkip=50#Destinations", view.Attribute("#DestinationsNext", "href"));
        Assert.True(view.Has("h3#Destinations"));
        Assert.Equal(71, view.Count("#DestinationAsset option"));
        Assert.Equal(["Every address", "Addresses that need you"], view.TextsOf("#DestinationShow option"));
        Assert.Empty(view.DeadEnds);

        (model, view) = await PressOnAsync(setup.Host, view, "#DestinationsNext", "Destinations");
        Assert.Equal(Expected(50, 20), DestinationIds(model));
        Assert.Equal("51 – 70, Total: 70", view.TextOf("#DestinationsRange"));
        Assert.Equal($"{ListPath}#Destinations", view.Attribute("#DestinationsPrev", "href"));
        (model, _) = await FollowAsync(setup.Host, "?destSkip=900");
        Assert.Equal(Expected(50, 20), DestinationIds(model));

        // Narrowed by the form: to those that need a person, then to an asset as well.
        var form = view.Part("#DestinationFilter");
        (model, view) = await FollowAsync(setup.Host, ListAddresses.Sent(form, ("destShow", "needs")), "Destinations");
        Assert.Equal(["dest-004", "dest-066"], DestinationIds(model));
        Assert.True(model.DestinationFilter is { NeedsOnly: true, Asset: null, Of: 70 });
        Assert.Equal("Addresses that need you", view.TextOf("#DestinationShow option[selected]"));
        Assert.Equal($"{ListPath}#Destinations", view.Attribute("#DestinationClear", "href"));
        (model, view) = await FollowAsync(setup.Host, ListAddresses.Sent(view.Part("#DestinationFilter"), ("destAsset", "A066")), "Destinations");
        Assert.Equal(["dest-066"], DestinationIds(model));
        SameQuery(Carried(("destAsset", "A066"), ("destShow", "needs")), ListAddresses.Sent(view.Part("#DestinationFilter")).Query);
        (model, _) = await FollowAsync(setup.Host, "?destAsset=a007");
        Assert.Equal(["dest-007"], DestinationIds(model));

        // No address matches: the page says so, and not that no address was ever read.
        (model, view) = await FollowAsync(setup.Host, "?destAsset=A007&destShow=needs");
        Assert.Empty(model.Destinations);
        Assert.False(view.Has("#DestinationsTable"));
        Assert.False(view.Has("#NoDestinations"));
        Assert.StartsWith("No address matches these filters.", view.TextOf("#DestinationsEmpty"));
        Assert.Equal($"{ListPath}#Destinations", view.Attribute("#DestinationsEmpty a", "href"));

        // Words the list does not offer narrow nothing.
        (model, view) = await FollowAsync(setup.Host, "?destAsset=ZZZ&destShow=all");
        Assert.False(model.DestinationFilter.Active);
        Assert.Equal(50, model.Destinations.Count);
        Assert.False(view.Has("#DestinationClear"));
    }

    [Fact]
    public async Task When_a_transfer_last_arrived_is_asked_for_the_addresses_the_page_shows_and_for_no_others()
    {
        var recording = new RecordingDatabase(database);
        await using var setup = await SetupAsync(recording: recording);
        var destinations = await DestinationsAsync(70);
        // A transfer arrived at the 2nd and at the 60th address.
        await EndedRunsAsync(setup, 2, Day(10), (i, run) =>
        {
            run.Kind = SettlementRunKind.Forward;
            run.TargetAsset = null;
            run.State = SettlementRunState.Done;
            run.DestinationId = i == 1 ? "dest-002" : "dest-060";
            run.ArrivalState = ArrivalState.Arrived;
            run.ArrivedAt = Day(11, i);
        });

        recording.Clear();
        var (model, _) = await FollowAsync(setup.Host, "?destSkip=50");
        Assert.Equal(destinations.Skip(50).Select(d => d.Id), DestinationIds(model));
        Assert.Equal(Day(11, 2), model.Destinations.Single(d => d.Id == "dest-060").LastArrivalAt);
        Assert.All(model.Destinations.Where(d => d.Id != "dest-060"), d => Assert.Null(d.LastArrivalAt));
        var asked = Assert.Single(recording.Sent, s => s.Text.Contains("\"ArrivedAt\"") && s.Text.Contains("max(", StringComparison.OrdinalIgnoreCase));
        var ids = Assert.Single(asked.Parameters.Select(p => p.Value).OfType<IEnumerable<string>>()).ToArray();
        Assert.Equal(DestinationIds(model).Order(StringComparer.Ordinal), ids.Order(StringComparer.Ordinal));

        (model, _) = await ListAsync(setup.Host);
        Assert.Equal(Day(11, 1), model.Destinations.Single(d => d.Id == "dest-002").LastArrivalAt);
    }

    // ---- Each list alone -----------------------------------------------------------------------------

    [Fact]
    public async Task Turning_a_page_of_one_list_or_narrowing_it_leaves_the_other_lists_of_the_page_where_they_are()
    {
        await using var setup = await SetupAsync();
        await PoolsAsync(setup, 120, (i, pool) => pool.Available = i % 2 == 0 ? 1m : 0m);
        await OpenRunsAsync(setup, 120, (i, run) => run.State = i % 2 == 0 ? SettlementRunState.Running : SettlementRunState.Ready);
        await DestinationsAsync(120, (i, destination) =>
        {
            if (i % 2 == 0)
                destination.SuspendedAt = Day(3);
        });
        await EndedRunsAsync(setup, 120, Day(10), (i, run) => run.State = i % 2 == 0 ? SettlementRunState.Failed : SettlementRunState.Cancelled);

        // Every list narrowed and on its second page, the pools with a size of their own.
        const string everything =
            "?poolShow=funds&poolSkip=50&poolCount=100&destShow=needs&destSkip=50&openState=Running&openSkip=50&state=Failed&skip=50";
        var (model, view) = await FollowAsync(setup.Host, everything);
        // 60 pools hold something: with 100 to a page the second page is the first again.
        var asked = Carried(("poolShow", "funds"), ("poolCount", "100"), ("destShow", "needs"), ("destSkip", "50"), ("openState", "Running"),
            ("openSkip", "50"), ("state", "Failed"), ("skip", "50"));
        Assert.Equal((0, 50, 50, 50), (model.PoolPager!.Skip, model.DestinationPager!.Skip, model.OpenPager!.Skip, model.Pager!.Skip));
        (string[] Pools, string[] Destinations, string[] Open, string[] Ended) Shown(SettlementPageViewModel page) =>
            (PoolIds(page), DestinationIds(page), Ids(page.OpenRuns), Ids(page.History));
        var before = Shown(model);
        Assert.Equal((60, 10, 10, 10), (before.Pools.Length, before.Destinations.Length, before.Open.Length, before.Ended.Length));

        // The links of each list change that list's own names and carry everything else as it is.
        IReadOnlyDictionary<string, string> Link(string selector) => ListAddresses.Of(view.Attribute(selector, "href")).Query;
        SameQuery(asked.Where(p => p.Key != "destSkip").ToDictionary(), Link("#DestinationsPrev"));
        SameQuery(asked.Where(p => p.Key != "openSkip").ToDictionary(), Link("#OpenPrev"));
        Assert.Equal("Destinations", ListAddresses.Of(view.Attribute("#DestinationsPrev", "href")).Fragment);
        Assert.Equal("Open", ListAddresses.Of(view.Attribute("#OpenPrev", "href")).Fragment);
        Assert.All(view.Parts("#PoolsSizes a, #DestinationsSizes a, #OpenSizes a, #HistorySizes a"), size =>
        {
            var address = ListAddresses.Of(size.Attribute("href"));
            Assert.Equal(("funds", "needs", "Running", "Failed", 50, 50),
                (address.Text("poolShow"), address.Text("destShow"), address.Text("openState"), address.Text("state"), address.Number("destSkip"),
                    address.Number("openSkip")));
        });

        // "Clear filters" of a list drops that list's filters and its page, and nothing of another list.
        SameQuery(asked.Where(p => p.Key != "poolShow").ToDictionary(), Link("#PoolClear"));
        SameQuery(asked.Where(p => p.Key is not ("destShow" or "destSkip")).ToDictionary(), Link("#DestinationClear"));
        SameQuery(asked.Where(p => p.Key is not ("openState" or "openSkip")).ToDictionary(), Link("#OpenClear"));
        SameQuery(asked.Where(p => p.Key is not ("state" or "skip")).ToDictionary(), Link("#HistoryClear"));

        // The form of a list sends what it narrows and, unseen, what the other lists have.
        IReadOnlyDictionary<string, string> Sent(string form) =>
            ListAddresses.Sent(view.Part(form)).Query.Where(p => p.Value.Length > 0).ToDictionary();
        SameQuery(asked, Sent("#PoolFilter"));
        SameQuery(asked.Where(p => p.Key != "destSkip").ToDictionary(), Sent("#DestinationFilter"));
        SameQuery(asked.Where(p => p.Key != "openSkip").ToDictionary(), Sent("#OpenFilter"));
        SameQuery(asked.Where(p => p.Key != "skip").ToDictionary(), Sent("#HistoryFilter"));
        Assert.All(new[] { "#PoolFilter", "#DestinationFilter", "#OpenFilter", "#HistoryFilter" }, form =>
            Assert.All(view.Part(form).Parts("input[type=hidden]"), field => Assert.Contains(field.Attribute("name"), SettlementListNames.All)));

        // Followed, each of them shows the other three lists as they were.
        void Unchanged(SettlementPageViewModel page, bool pools = true, bool destinations = true, bool open = true, bool ended = true)
        {
            var after = Shown(page);
            if (pools)
                Assert.Equal(before.Pools, after.Pools);
            if (destinations)
                Assert.Equal(before.Destinations, after.Destinations);
            if (open)
                Assert.Equal(before.Open, after.Open);
            if (ended)
                Assert.Equal(before.Ended, after.Ended);
        }
        var (next, _) = await PressOnAsync(setup.Host, view, "#DestinationsPrev", "Destinations");
        Unchanged(next, destinations: false);
        Assert.Equal(50, next.Destinations.Count);
        (next, _) = await PressOnAsync(setup.Host, view, "#OpenPrev", "Open");
        Unchanged(next, open: false);
        Assert.Equal(50, next.OpenRuns.Count);
        (next, _) = await PressOnAsync(setup.Host, view, "#PoolClear", "Pools");
        Unchanged(next, pools: false);
        Assert.Equal(100, next.Pools.Count);
        (next, _) = await FollowAsync(setup.Host, ListAddresses.Sent(view.Part("#HistoryFilter"), ("state", "Cancelled")), "History");
        Unchanged(next, ended: false);
        Assert.Equal(50, next.History.Count);
        Assert.All(next.History, run => Assert.Equal(SettlementRunState.Cancelled, run.State));
        Assert.Empty(view.DeadEnds);
    }

    // ---- Needs you -----------------------------------------------------------------------------------

    [Fact]
    public async Task Needs_you_names_the_first_twenty_of_each_kind_and_counts_the_rest_with_a_link_to_the_list_narrowed_to_them()
    {
        await using var setup = await SetupAsync();
        var cap = SettlementPageViewModel.NeedsYouLength;
        Assert.Equal(20, cap);
        // 25 runs that wait for a person and 23 transfers that wait for approval, among 60 runs.
        await OpenRunsAsync(setup, 60, (i, run) =>
        {
            if (i <= 25)
                run.State = SettlementRunState.NeedsPerson;
            else if (i <= 48)
                (run.Kind, run.TargetAsset, run.State) = (SettlementRunKind.Forward, null, SettlementRunState.AwaitingApproval);
        });
        // 31 pools that stopped and 22 others with an amount missing, among 60 pools.
        await PoolsAsync(setup, 60, (i, pool) =>
        {
            pool.FailedRuns = i <= 31 ? SettlementRuns.FailedRunsToStop : 0;
            pool.Shortfall = i is > 31 and <= 53 ? 1m : 0m;
        });
        // 24 addresses the exchange showed another address for, among 60 addresses.
        await DestinationsAsync(60, (i, destination) =>
        {
            if (i > 36)
                destination.SuspendedAt = Day(3);
        });

        var (model, view) = await ListAsync(setup.Host);
        int Rows(NeedsYouKind kind) => model.NeedsYou.Count(n => n.Kind == kind);
        Assert.Equal((cap, cap, cap, cap, cap),
            (Rows(NeedsYouKind.Run), Rows(NeedsYouKind.Approval), Rows(NeedsYouKind.PoolStopped), Rows(NeedsYouKind.Shortfall), Rows(NeedsYouKind.Destination)));
        Assert.Equal(100, view.Count("#NeedsYou li") - model.MoreNeedsYou.Count);
        // The first of each kind, in the order of the list they are in.
        Assert.Equal(Enumerable.Range(1, cap).Select(i => $"open-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Run).Select(n => n.RunId));
        Assert.Equal(Enumerable.Range(26, cap).Select(i => $"open-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Approval).Select(n => n.RunId));
        Assert.Equal(Enumerable.Range(1, cap).Select(i => $"pool-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.PoolStopped).Select(n => n.PoolId));
        Assert.Equal(Enumerable.Range(32, cap).Select(i => $"pool-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Shortfall).Select(n => n.PoolId));
        Assert.Equal(Enumerable.Range(37, cap).Select(i => $"dest-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Destination).Select(n => n.DestinationId));

        Assert.Equal(
            [
                (NeedsYouKind.Run, 5, "Open"), (NeedsYouKind.Approval, 3, "Open"), (NeedsYouKind.Destination, 4, "Destinations"),
                (NeedsYouKind.PoolStopped, 11, "Pools"), (NeedsYouKind.Shortfall, 2, "Pools")
            ],
            model.MoreNeedsYou.Select(m => (m.Kind, m.Count, m.Fragment)));
        Assert.Equal("5 more runs need a decision. Show them", view.TextOf("#More-Run"));
        Assert.Equal("3 more transfers wait for approval. Show them", view.TextOf("#More-Approval"));
        Assert.Equal("4 more addresses wait to be confirmed or read again. Show them", view.TextOf("#More-Destination"));
        Assert.Equal("11 more pools stopped after three runs in a row failed. Show them", view.TextOf("#More-PoolStopped"));
        Assert.Equal("2 more pools have an amount missing. Show them", view.TextOf("#More-Shortfall"));
        Assert.Equal($"{ListPath}?openState=NeedsPerson#Open", view.Attribute("#More-Run a", "href"));
        Assert.Equal($"{ListPath}?openState=AwaitingApproval#Open", view.Attribute("#More-Approval a", "href"));
        Assert.Equal($"{ListPath}?destShow=needs#Destinations", view.Attribute("#More-Destination a", "href"));
        Assert.Equal($"{ListPath}?poolShow=needs#Pools", view.Attribute("#More-PoolStopped a", "href"));
        Assert.Equal($"{ListPath}?poolShow=needs#Pools", view.Attribute("#More-Shortfall a", "href"));
        Assert.Empty(view.DeadEnds);

        // Each link shows all of them: the ones "Needs you" names and the rest.
        var (all, _) = await PressOnAsync(setup.Host, view, "#More-Run a", "Open");
        Assert.Equal(Enumerable.Range(1, 25).Select(i => $"open-{i:D3}"), Ids(all.OpenRuns));
        (all, _) = await PressOnAsync(setup.Host, view, "#More-Approval a", "Open");
        Assert.Equal(Enumerable.Range(26, 23).Select(i => $"open-{i:D3}"), Ids(all.OpenRuns));
        (all, _) = await PressOnAsync(setup.Host, view, "#More-Destination a", "Destinations");
        Assert.Equal(Enumerable.Range(37, 24).Select(i => $"dest-{i:D3}"), DestinationIds(all));
        (all, var pools) = await PressOnAsync(setup.Host, view, "#More-PoolStopped a", "Pools");
        Assert.Equal(Enumerable.Range(1, 50).Select(i => $"pool-{i:D3}"), PoolIds(all));
        Assert.Equal("1 – 50, Total: 53", pools.TextOf("#PoolsRange"));

        // The links keep what the other lists of the page have, with the size of their own list, and start
        // their own list at its first row without the filters it had.
        (model, view) = await FollowAsync(setup.Host,
            "?openSkip=50&openState=Ready&poolSkip=50&poolAsset=A001&destSkip=50&destCount=100&destAsset=A001&state=Failed");
        Assert.Equal((0, 0, 0), (model.OpenPager!.Skip, model.PoolPager!.Skip, model.DestinationPager!.Skip));
        (model, view) = await FollowAsync(setup.Host, "?openSkip=50&poolSkip=50&destCount=100&state=Failed");
        Assert.Equal((50, 50, 0), (model.OpenPager!.Skip, model.PoolPager!.Skip, model.DestinationPager!.Skip));
        // The page of a list changes nothing of what "Needs you" names.
        Assert.Equal(Enumerable.Range(1, cap).Select(i => $"open-{i:D3}"), model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Run).Select(n => n.RunId));
        SameQuery(Carried(("openState", "NeedsPerson"), ("poolSkip", "50"), ("destCount", "100"), ("state", "Failed")),
            ListAddresses.Of(view.Attribute("#More-Run a", "href")).Query);
        SameQuery(Carried(("openState", "AwaitingApproval"), ("poolSkip", "50"), ("destCount", "100"), ("state", "Failed")),
            ListAddresses.Of(view.Attribute("#More-Approval a", "href")).Query);
        SameQuery(Carried(("poolShow", "needs"), ("openSkip", "50"), ("destCount", "100"), ("state", "Failed")),
            ListAddresses.Of(view.Attribute("#More-PoolStopped a", "href")).Query);
        SameQuery(Carried(("poolShow", "needs"), ("openSkip", "50"), ("destCount", "100"), ("state", "Failed")),
            ListAddresses.Of(view.Attribute("#More-Shortfall a", "href")).Query);
        SameQuery(Carried(("destShow", "needs"), ("destCount", "100"), ("openSkip", "50"), ("poolSkip", "50"), ("state", "Failed")),
            ListAddresses.Of(view.Attribute("#More-Destination a", "href")).Query);
        // A list that is narrowed already is opened narrowed to what needs a person, and to nothing else.
        (model, view) = await FollowAsync(setup.Host, "?openState=Ready&poolAsset=A001&destAsset=A001");
        SameQuery(Carried(("openState", "NeedsPerson"), ("poolAsset", "A001"), ("destAsset", "A001")),
            ListAddresses.Of(view.Attribute("#More-Run a", "href")).Query);
        SameQuery(Carried(("poolShow", "needs"), ("openState", "Ready"), ("destAsset", "A001")),
            ListAddresses.Of(view.Attribute("#More-PoolStopped a", "href")).Query);
        SameQuery(Carried(("destShow", "needs"), ("openState", "Ready"), ("poolAsset", "A001")),
            ListAddresses.Of(view.Attribute("#More-Destination a", "href")).Query);
    }

    [Fact]
    public async Task A_store_with_no_more_of_a_kind_than_needs_you_lists_sees_every_one_and_no_line_about_more()
    {
        await using var setup = await SetupAsync();
        var cap = SettlementPageViewModel.NeedsYouLength;
        await OpenRunsAsync(setup, cap, (_, run) => run.State = SettlementRunState.NeedsPerson);
        await PoolsAsync(setup, cap, (_, pool) => pool.FailedRuns = SettlementRuns.FailedRunsToStop);
        await DestinationsAsync(cap, (_, destination) => destination.SuspendedAt = Day(3));

        var (model, view) = await ListAsync(setup.Host);
        Assert.Equal(3 * cap, model.NeedsYou.Count);
        Assert.Empty(model.MoreNeedsYou);
        Assert.Equal(3 * cap, view.Count("#NeedsYou li"));
        Assert.False(view.Has("[id^=More-]"));
    }

    [Fact]
    public async Task Transfers_not_seen_at_the_main_account_beyond_the_twenty_needs_you_names_are_counted_and_stay_in_their_own_list()
    {
        await using var setup = await SetupAsync();
        // 23 transfers that left a day ago, each to an address of its own, none of them seen.
        await DestinationsAsync(23);
        await using (var db = database.CreateContext())
        {
            for (var i = 1; i <= 23; i++)
            {
                var ended = Day(5).AddMinutes(i);
                db.SettlementRuns.Add(new SettlementRunData
                {
                    Id = $"late-{i:D3}", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey,
                    HoldKey = setup.Account.AccountKey, Kind = SettlementRunKind.Forward, Asset = $"A{i:D3}", PoolId = "pool-made", Amount = 40m,
                    ReservedAmount = 41m, State = SettlementRunState.Done, DestinationId = $"dest-{i:D3}", ArrivalState = ArrivalState.Overdue,
                    ExpectedArrival = 40m, CreatedAt = ended.AddMinutes(-2), UpdatedAt = ended, FinishedAt = ended
                });
                db.SettlementSteps.Add(new SettlementStepData
                {
                    Id = $"late-step-{i:D3}", RunId = $"late-{i:D3}", Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = $"late-client-{i:D3}",
                    Asset = $"A{i:D3}", Amount = 40m, State = SettlementStepState.Done, RequestedAt = ended.AddMinutes(-1), AnsweredAt = ended,
                    NetworkId = "tron", Chain = "TRX"
                });
            }
            await db.SaveChangesAsync();
        }

        var (model, view) = await FollowAsync(setup.Host, "?poolCount=100");
        Assert.Equal(23, model.AwaitedRuns.Count);
        var arrivals = model.NeedsYou.Where(n => n.Kind == NeedsYouKind.Arrival).ToList();
        // The newest first, as their list has them.
        Assert.Equal(Enumerable.Range(4, 20).Reverse().Select(i => $"late-{i:D3}"), arrivals.Select(n => n.RunId));
        var more = Assert.Single(model.MoreNeedsYou, m => m.Kind == NeedsYouKind.Arrival);
        Assert.Equal((3, "Awaited"), (more.Count, more.Fragment));
        Assert.Equal("3 more transfers have not been seen at the main account. Show them", view.TextOf("#More-Arrival"));
        // They are on this page, in the list of the transfers whose arrival is awaited: the link leads there
        // and changes nothing else of the page.
        var link = ListAddresses.Of(view.Attribute("#More-Arrival a", "href"));
        Assert.Equal((ListPath, "Awaited"), (link.Path, link.Fragment));
        SameQuery(Carried(("poolCount", "100")), link.Query);
        Assert.Equal(23, view.Count("div#Awaited #AwaitedRuns tbody tr"));
        // An address a transfer was not seen at can be read again: all 23 need a person as addresses too.
        Assert.Equal(20, model.NeedsYou.Count(n => n.Kind == NeedsYouKind.Destination));
        Assert.Equal(3, Assert.Single(model.MoreNeedsYou, m => m.Kind == NeedsYouKind.Destination).Count);
    }

    [Fact]
    public async Task A_line_of_needs_you_about_an_address_leads_to_the_page_of_the_addresses_that_shows_it()
    {
        await using var setup = await SetupAsync();
        // 130 addresses; the exchange showed another address for the 7th, the 60th and the 125th.
        await DestinationsAsync(130, (i, destination) =>
        {
            if (i is 7 or 60 or 125)
                destination.SuspendedAt = Day(3);
        });
        NeedsYouRowViewModel RowOf(SettlementPageViewModel page, string id) =>
            page.NeedsYou.Single(n => n.Kind == NeedsYouKind.Destination && n.DestinationId == id);
        string LinkOf(RenderedView page, int index) => page.Parts("#NeedsYou li a").Where(a => a.Text == "Look at the address").ElementAt(index).Attribute("href")!;

        // On the first page the 7th is on the page and the others are on later ones.
        var (model, view) = await ListAsync(setup.Host);
        Assert.Null(RowOf(model, "dest-007").DestinationPage);
        Assert.Equal("#Destination-dest-007", LinkOf(view, 0));
        Assert.True(view.Has("tr#Destination-dest-007"));
        Assert.Equal($"{ListPath}?destSkip=50#Destination-dest-060", LinkOf(view, 1));
        Assert.Equal($"{ListPath}?destSkip=100#Destination-dest-125", LinkOf(view, 2));
        Assert.False(view.Has("tr#Destination-dest-060"));

        // The link opens the page that has the line.
        (model, view) = await FollowAsync(setup.Host, ListAddresses.Of(LinkOf(view, 1)), "Destination-dest-060");
        Assert.True(view.Has("tr#Destination-dest-060"));
        Assert.Equal("#Destination-dest-060", LinkOf(view, 1));
        Assert.Equal($"{ListPath}#Destination-dest-007", LinkOf(view, 0));
        Assert.Equal($"{ListPath}?destSkip=100#Destination-dest-125", LinkOf(view, 2));

        // With another size of a page the address is on another page, and the link says which.
        (model, view) = await FollowAsync(setup.Host, "?destCount=100");
        Assert.Equal("#Destination-dest-060", LinkOf(view, 1));
        SameQuery(Carried(("destCount", "100"), ("destSkip", "100")), ListAddresses.Of(LinkOf(view, 2)).Query);
        (model, view) = await FollowAsync(setup.Host, "?destCount=100&destSkip=100");
        Assert.Equal("#Destination-dest-125", LinkOf(view, 2));
        SameQuery(Carried(("destCount", "100")), ListAddresses.Of(LinkOf(view, 1)).Query);
        Assert.Equal($"{ListPath}?destCount=100#Destination-dest-060", LinkOf(view, 1));

        // A list narrowed to an asset does not show the line: the link opens the whole list at its page and
        // keeps what the other lists of the page have.
        (model, view) = await FollowAsync(setup.Host, "?destAsset=A001&poolCount=100&state=Failed&skip=50");
        Assert.Equal(["dest-001"], DestinationIds(model));
        var whole = ListAddresses.Of(LinkOf(view, 1));
        SameQuery(Carried(("destSkip", "50"), ("poolCount", "100"), ("state", "Failed"), ("skip", "50")), whole.Query);
        (model, view) = await FollowAsync(setup.Host, whole, "Destination-dest-060");
        Assert.True(view.Has("tr#Destination-dest-060"));
        Assert.False(model.DestinationFilter.Active);
        // Narrowed to the addresses that need a person, the line is on the page again.
        (model, view) = await FollowAsync(setup.Host, "?destShow=needs");
        Assert.All(Enumerable.Range(0, 3), index => Assert.StartsWith("#Destination-dest-", LinkOf(view, index)));
        Assert.Equal(3, view.Count("#DestinationsTable tbody tr"));
    }
}
