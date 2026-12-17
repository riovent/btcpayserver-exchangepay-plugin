using System.Net;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>The deposits pages: the lists, reading an account on request, and the decisions a person takes there.</summary>
public sealed class DepositsPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-deposits";
    private const string Other = "store-deposits-other";
    private const string NobodyWaited = "No invoice that is open or still watched has used this account for this asset.";

    private static UIExchangePayDepositsController Controller(TestHost host, string store = Store, StoreData? data = null) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            host.Names, new PlainLocalizer()), store, data);

    /// <summary>A store that has settings for the given assets.</summary>
    private static StoreData Accepting(params string[] assets)
    {
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        foreach (var asset in assets)
            store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId(asset), new JObject());
        return store;
    }

    /// <summary>A deposit on an account no invoice waits on, found by reading the account.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id = "dep-1", decimal amount = 25m,
        DepositState state = DepositState.Settled, string? networkId = "tron")
    {
        account.Exchange.Put(host.Deposit(id, amount, networkId: networkId, state: state));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    /// <summary>
    /// The second step of crediting by hand as a person takes it: the page is asked for first, and the
    /// confirmation carries what that page showed.
    /// </summary>
    private static async Task<IActionResult> ConfirmAsync(UIExchangePayDepositsController controller, TestHost host, string depositId,
        string invoiceId)
    {
        var asked = Pages.Model<AssignDepositViewModel>(await Controller(host).Assign(depositId, invoiceId));
        return await controller.Assign(depositId, invoiceId, true, asked.Shown);
    }

    /// <summary>A deposit the rules credited to an invoice that waited on the account.</summary>
    private static async Task<DepositData> CreditedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled)
    {
        await host.ReserveAsync(Store, invoiceId);
        account.Exchange.Put(host.Deposit(id, 40m, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        return deposit;
    }

    /// <summary>Every invoice ran out and BTCPay Server stopped watching it: nothing waits on any account.</summary>
    private static async Task StopWatchingAsync(TestHost host)
    {
        foreach (var reservation in await host.AllReservationsAsync())
        {
            await host.Reservations.ReleaseAsync(reservation.Id);
            if (reservation.LateUntil >= host.Now)
                host.Time.Now = reservation.LateUntil.AddHours(1);
        }
    }

    private static async Task<DepositsViewModel> ListAsync(TestHost host, string? show = null, int skip = 0, string store = Store,
        StoreData? data = null)
    {
        var result = await Controller(host, store, data).Deposits(show, skip);
        Assert.Equal("/Views/ExchangePay/Deposits.cshtml", Pages.ViewName(result));
        return Pages.Model<DepositsViewModel>(result);
    }

    private static async Task<DepositViewModel> OpenAsync(TestHost host, string depositId, string store = Store)
    {
        var result = await Controller(host, store).Deposit(depositId);
        Assert.Equal("/Views/ExchangePay/Deposit.cshtml", Pages.ViewName(result));
        return Pages.Model<DepositViewModel>(result);
    }

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    // ---- The lists --------------------------------------------------------------------------------

    [Fact]
    public async Task A_store_without_deposits_sees_empty_lists_and_nothing_to_read()
    {
        await using var host = await TestHost.CreateAsync(database);

        var model = await ListAsync(host);

        Assert.Equal(DepositLists.Open, model.Show);
        Assert.Empty(model.Deposits);
        Assert.Equal((0, 0, 0), (model.OpenCount, model.AsideCount, model.CreditedCount));
        Assert.Equal((0, 0), (model.Skip, model.Total));
        Assert.False(model.Filtered);
        Assert.Empty(model.LookAccounts);
        Assert.Empty(model.LookAssets);
        Assert.False(model.CanLook);
    }

    [Fact]
    public async Task A_deposit_no_invoice_was_credited_with_waits_for_a_decision()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account);

        var model = await ListAsync(host);

        var row = Assert.Single(model.Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal("dep-1", row.ExchangeDepositId);
        Assert.Equal("Main account", row.AccountLabel);
        Assert.Equal(account.Id, row.AccountId);
        Assert.Equal("Binance", row.ExchangeName);
        Assert.Equal("USDT", row.Asset);
        Assert.Equal(25m, row.Amount);
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("tx-dep-1", row.TxId);
        Assert.Equal(NobodyWaited, row.Reason);
        Assert.False(row.HasOwner);
        Assert.NotNull(row.NetworkName);
        Assert.Equal((1, 0, 0), (model.OpenCount, model.AsideCount, model.CreditedCount));
        Assert.Equal(1, model.Total);
    }

    [Fact]
    public async Task Each_deposit_is_to_decide_set_aside_or_with_an_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-credited");
        await StopWatchingAsync(host);
        var open = await StrayAsync(host, account, "dep-open");
        var aside = await StrayAsync(host, account, "dep-aside");
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, aside.Id, true));

        var toDecide = await ListAsync(host);
        var setAside = await ListAsync(host, "aside");
        var credited = await ListAsync(host, "CREDITED ");
        var unknown = await ListAsync(host, "everything");

        Assert.Equal("dep-open", Assert.Single(toDecide.Deposits).ExchangeDepositId);
        Assert.Equal(open.Id, toDecide.Deposits[0].Id);
        Assert.Equal(DepositLists.Aside, setAside.Show);
        var asideRow = Assert.Single(setAside.Deposits);
        Assert.Equal("dep-aside", asideRow.ExchangeDepositId);
        Assert.NotNull(asideRow.SetAsideAt);
        Assert.Equal(DepositLists.Credited, credited.Show);
        var creditedRow = Assert.Single(credited.Deposits);
        Assert.Equal("dep-credited", creditedRow.ExchangeDepositId);
        Assert.Equal("inv-1", creditedRow.InvoiceId);
        Assert.False(creditedRow.AssignedManually);
        // A list that does not exist is the list of deposits to decide on.
        Assert.Equal(DepositLists.Open, unknown.Show);
        Assert.Equal("dep-open", Assert.Single(unknown.Deposits).ExchangeDepositId);
        foreach (var model in new[] { toDecide, setAside, credited })
            Assert.Equal((1, 1, 1), (model.OpenCount, model.AsideCount, model.CreditedCount));
    }

    [Fact]
    public async Task Another_stores_deposits_are_neither_listed_nor_opened_nor_changed()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var theirs = await host.AddAccountAsync(Other);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, theirs);

        Assert.Empty((await ListAsync(host)).Deposits);
        Assert.Single((await ListAsync(host, store: Other)).Deposits);
        Assert.IsType<NotFoundResult>(await Controller(host).Deposit(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).ReadAgain(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).Assign(deposit.Id, "inv-1", true));
        Assert.IsType<NotFoundResult>(await Controller(host).SetAside(deposit.Id, true));
        Assert.IsType<NotFoundResult>(await Controller(host).Deposit("no-such-deposit"));

        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.Null(row.SetAsideAt);
        Assert.Empty(host.Payments.Added);
        // Reading again would have asked the exchange.
        Assert.Equal(1, Reads(theirs));
    }

    [Fact]
    public async Task A_long_list_comes_in_pages_newest_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        const int count = DepositsViewModel.CountDefault + 3;
        for (var i = 1; i <= count; i++)
        {
            host.Advance(TimeSpan.FromMinutes(1));
            await StrayAsync(host, account, $"dep-{i:D3}");
        }

        var first = await ListAsync(host);
        var second = await ListAsync(host, skip: DepositsViewModel.CountDefault);
        var negative = await ListAsync(host, skip: -20);
        var behind = await ListAsync(host, skip: 5000);

        Assert.Equal(DepositsViewModel.CountDefault, first.Deposits.Count);
        Assert.Equal($"dep-{count:D3}", first.Deposits[0].ExchangeDepositId);
        Assert.Equal((0, DepositsViewModel.CountDefault, count), (first.Skip, first.Count, first.Total));
        Assert.Equal(3, second.Deposits.Count);
        Assert.Equal("dep-001", second.Deposits[^1].ExchangeDepositId);
        Assert.Equal((DepositsViewModel.CountDefault, count), (second.Skip, second.Total));
        Assert.Equal(0, negative.Skip);
        Assert.Empty(first.Deposits.Select(d => d.Id).Intersect(second.Deposits.Select(d => d.Id)));
        // A page behind the end would be a page of nothing with no way on: the last page is shown instead.
        Assert.Equal(DepositsViewModel.CountDefault, behind.Skip);
        Assert.Equal(second.Deposits.Select(d => d.Id), behind.Deposits.Select(d => d.Id));
    }

    // ---- Pages, page sizes and what a list is narrowed to ------------------------------------------

    /// <summary>
    /// Deposits put into the database as reads would have left them, one a minute up to now and the last
    /// one newest: a long list is there at once. Without <paramref name="each"/> they wait for a decision.
    /// </summary>
    private static async Task<List<DepositData>> SeedAsync(TestHost host, TestAccount account, int count, string prefix = "seed",
        Action<int, DepositData>? each = null)
    {
        var rows = new List<DepositData>();
        for (var i = 1; i <= count; i++)
        {
            var at = host.Now.AddMinutes(i - count);
            var row = new DepositData
            {
                Id = $"row-{prefix}-{i:D4}",
                AccountId = account.Id,
                AccountKey = account.AccountKey,
                DepositId = $"{prefix}-{i:D4}",
                Asset = "USDT",
                NetworkId = "tron",
                Chain = "TRX",
                Amount = 10m + i,
                State = DepositState.Settled,
                RawStatus = "ok",
                TxId = $"tx-{prefix}-{i:D4}",
                Timestamp = at,
                FirstSeen = at,
                LastSeen = at,
                Attribution = AttributionKind.Unmatched,
                Reason = "Nobody waited."
            };
            each?.Invoke(i, row);
            rows.Add(row);
        }
        await using var db = host.Database.CreateContext();
        db.Deposits.AddRange(rows);
        await db.SaveChangesAsync();
        return rows;
    }

    /// <summary>Makes a seeded deposit one that belongs to an invoice of the store, with its payment written.</summary>
    private static void Credit(DepositData row, string invoiceId, string store = Store)
    {
        row.StoreId = store;
        row.InvoiceId = invoiceId;
        row.PaymentMethodId = row.Asset + "-EXCHANGEPAY";
        row.Attribution = AttributionKind.Matched;
        row.Reason = null;
        row.PaymentId = row.AccountKey + ":" + row.DepositId;
        row.PaymentStatus = nameof(RecordedPaymentStatus.Settled);
    }

    /// <summary>
    /// Opens the list at an address, the way a browser would: the values of the address reach the action
    /// as MVC binds them, and the request carries the address, from which the pager makes its links.
    /// </summary>
    private static async Task<(DepositsViewModel Model, RenderedView Page)> BrowseAsync(TestHost host, string query = "", string store = Store,
        StoreData? data = null)
    {
        var controller = Controller(host, store, data);
        controller.Request.Path = $"/plugins/{store}/exchangepay/deposits";
        controller.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(query.Length == 0 ? "" : "?" + query);
        var values = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
        // Of a value the address holds twice the first one counts, as for MVC.
        string? Text(string name) => values.TryGetValue(name, out var value) ? value[0] : null;
        // A number that is not one leaves the parameter at its default, as model binding does.
        int Number(string name, int otherwise) => int.TryParse(Text(name), out var number) ? number : otherwise;
        var result = await controller.Deposits(Text("show"), Number("skip", 0), Number("count", DepositsViewModel.CountDefault),
            Text("account"), Text("asset"), Text("state"), Text("from"), Text("to"), Text("searchText"), Text("timezone"));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposits), result);
        Assert.Empty(page.DeadEnds);
        return (Pages.Model<DepositsViewModel>(result), page);
    }

    /// <summary>The values of the address a link of the page leads to. The page itself must be the list.</summary>
    private static Dictionary<string, string> LinkOf(RenderedView page, string selector)
    {
        var href = page.Attribute(selector, "href");
        Assert.NotNull(href);
        var address = new Uri(new Uri(Pages.Root), href);
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits", address.AbsolutePath);
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(address.Query)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }

    private static string[] Ids(DepositsViewModel model) => model.Deposits.Select(d => d.ExchangeDepositId).ToArray();

    private const string Next = "#DepositPages a.page-link:contains('Next')";
    private const string Prev = "#DepositPages a.page-link:contains('Prev')";
    private static string Size(int size) => $"#DepositPages ul.pagination.ms-auto a.page-link:contains('{size}')";

    [Fact]
    public async Task The_page_size_is_one_of_the_pager_s_sizes_and_any_other_counts_as_the_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SeedAsync(host, account, 520);

        foreach (var size in DepositsViewModel.PageSizes)
        {
            var (model, _) = await BrowseAsync(host, $"count={size}");
            Assert.Equal((size, size, 520), (model.Count, model.Deposits.Count, model.Total));
        }
        foreach (var other in new[] { "0", "-50", "7", "51", "501", "100000", "many", "" })
        {
            var (model, _) = await BrowseAsync(host, $"count={other}");
            Assert.Equal((DepositsViewModel.CountDefault, DepositsViewModel.CountDefault), (model.Count, model.Deposits.Count));
        }
        // The last page of the largest size holds what is left.
        var (last, _) = await BrowseAsync(host, "count=500&skip=500");
        Assert.Equal(20, last.Deposits.Count);
        Assert.Equal("seed-0001", last.Deposits[^1].ExchangeDepositId);
    }

    [Fact]
    public async Task The_pager_moves_forwards_and_backwards_and_changes_the_page_size()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SeedAsync(host, account, 230);

        var (first, firstPage) = await BrowseAsync(host);
        Assert.Equal("seed-0230", Ids(first)[0]);
        Assert.False(firstPage.Has(Prev));
        Assert.Contains("1 – 50, Total: 230", firstPage.TextOf("#DepositPages"));
        var next = LinkOf(firstPage, Next);
        Assert.Equal(("50", "50"), (next["skip"], next["count"]));

        var (second, secondPage) = await BrowseAsync(host, "skip=50&count=50");
        Assert.Equal("seed-0180", Ids(second)[0]);
        Assert.Equal("0", LinkOf(secondPage, Prev)["skip"]);
        Assert.Equal("100", LinkOf(secondPage, Next)["skip"]);

        // A larger page starts where the smaller one stood, and the pager steps by its size from there.
        var larger = LinkOf(secondPage, Size(100));
        Assert.Equal(("50", "100"), (larger["skip"], larger["count"]));
        var (third, thirdPage) = await BrowseAsync(host, "skip=50&count=100");
        Assert.Equal((100, "seed-0180", "seed-0081"), (third.Deposits.Count, Ids(third)[0], Ids(third)[^1]));
        Assert.Equal(("150", "100"), (LinkOf(thirdPage, Next)["skip"], LinkOf(thirdPage, Next)["count"]));
        Assert.Equal("0", LinkOf(thirdPage, Prev)["skip"]);

        var (last, lastPage) = await BrowseAsync(host, "skip=150&count=100");
        Assert.Equal((80, "seed-0001"), (last.Deposits.Count, Ids(last)[^1]));
        Assert.False(lastPage.Has(Next));
        Assert.Equal("50", LinkOf(lastPage, Prev)["skip"]);
        // Only the sizes that the list fills are offered.
        Assert.True(lastPage.Has(Size(100)));
        Assert.False(lastPage.Has(Size(250)));
    }

    [Fact]
    public async Task A_list_that_fits_one_page_shows_no_pager()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SeedAsync(host, account, DepositsViewModel.CountDefault);

        var (model, page) = await BrowseAsync(host);

        Assert.Equal(DepositsViewModel.CountDefault, model.Deposits.Count);
        Assert.Equal(0, page.Count("#DepositPages a"));
        // Nothing is narrowed, so the number of the list is the one on its tab.
        Assert.False(page.Has("#FilteredTotal"));
        Assert.False(page.Has("#ClearFilters"));
    }

    /// <summary>
    /// Three accounts' worth of deposits over three days: two accounts of the store, two assets, every
    /// state, every list. The newest is first in each list.
    /// </summary>
    private static async Task<(TestAccount First, TestAccount Second)> MixedAsync(TestHost host)
    {
        var first = await host.AddAccountAsync(Store, label: "First");
        var second = await host.AddAccountAsync(Store, label: "Second", exchange: "kraken");
        var elsewhere = await host.AddAccountAsync(Other, label: "Elsewhere");
        var noon = host.Now;
        DepositData Row(TestAccount account, string id, int daysAgo, string asset = "USDT", DepositState state = DepositState.Settled,
            string? rowId = null) => new()
        {
            Id = rowId ?? "row-" + id,
            AccountId = account.Id,
            AccountKey = account.AccountKey,
            DepositId = id,
            Asset = asset,
            NetworkId = "tron",
            Chain = "TRX",
            Amount = 25m,
            State = state,
            RawStatus = "ok",
            TxId = "tx-" + id,
            Timestamp = noon.AddDays(-daysAgo),
            FirstSeen = noon.AddDays(-daysAgo),
            LastSeen = noon,
            Attribution = AttributionKind.Unmatched,
            Reason = "Nobody waited."
        };
        DepositData Owned(DepositData row, string invoiceId, string store = Store)
        {
            Credit(row, invoiceId, store);
            // A deposit the exchange has not finished has a payment that does not count yet.
            if (row.State is not (DepositState.Settled or DepositState.Failed))
                row.PaymentStatus = nameof(RecordedPaymentStatus.Processing);
            else if (row.State == DepositState.Failed)
                row.PaymentStatus = nameof(RecordedPaymentStatus.Unaccounted);
            return row;
        }
        DepositData Aside(DepositData row)
        {
            row.SetAsideAt = noon;
            return row;
        }
        DepositData Unpaid(DepositData row)
        {
            row.PaymentId = null;
            row.PaymentStatus = null;
            return row;
        }

        await using var db = host.Database.CreateContext();
        db.Deposits.AddRange(
            // To decide.
            Row(first, "open-1", 0),
            Row(first, "open-2", 1, "USDC"),
            Row(second, "open-3", 2),
            Row(second, "open-4", 2, state: DepositState.Held),
            Row(first, "open-5", 3, state: DepositState.Failed),
            // Set aside.
            Aside(Row(first, "aside-1", 0)),
            Aside(Row(second, "aside-2", 1, "USDC")),
            Aside(Row(second, "aside-3", 2, state: DepositState.Failed)),
            // With an invoice.
            Owned(Row(first, "paid-1", 0), "inv-1"),
            Owned(Row(first, "paid-2", 1, "USDC"), "inv-2"),
            Owned(Row(second, "paid-3", 1), "inv-2"),
            Owned(Row(second, "paid-4", 2, state: DepositState.Failed), "inv-4"),
            Owned(Row(second, "paid-5", 3, "USDC", DepositState.Processing), "inv-5"),
            Owned(Row(first, "paid-6", 3, state: DepositState.Pending), "inv-6"),
            Unpaid(Owned(Row(first, "paid-7", 0, "USDC"), "inv-7")),
            Unpaid(Owned(Row(second, "paid-8", 2), "inv-8")),
            // Another store's, one of them with the ids this store searches for.
            Owned(Row(elsewhere, "paid-1", 0, rowId: "other-paid-1"), "inv-other", Other),
            Row(elsewhere, "open-1", 0, rowId: "other-open-1"));
        await db.SaveChangesAsync();
        return (first, second);
    }

    [Fact]
    public async Task Each_filter_narrows_each_list_by_itself()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await MixedAsync(host);
        async Task<string[]> ShownAsync(string query) => Ids((await BrowseAsync(host, query)).Model);

        // Nothing narrowed: what each list holds, newest first and by id where two are of one moment.
        Assert.Equal(["open-1", "open-2", "open-3", "open-4", "open-5"], await ShownAsync(""));
        Assert.Equal(["aside-1", "aside-2", "aside-3"], await ShownAsync("show=aside"));
        Assert.Equal(["paid-1", "paid-7", "paid-2", "paid-3", "paid-4", "paid-8", "paid-5", "paid-6"], await ShownAsync("show=credited"));
        Assert.Equal(["paid-7", "paid-8"], await ShownAsync("show=unwritten"));
        Assert.Equal(["paid-5", "paid-6"], await ShownAsync("show=unfinished"));

        // The account.
        Assert.Equal(["open-1", "open-2", "open-5"], await ShownAsync($"account={first.Id}"));
        Assert.Equal(["open-3", "open-4"], await ShownAsync($"account={second.Id}"));
        Assert.Equal(["aside-2", "aside-3"], await ShownAsync($"show=aside&account={second.Id}"));
        Assert.Equal(["paid-1", "paid-7", "paid-2", "paid-6"], await ShownAsync($"show=credited&account={first.Id}"));
        Assert.Equal(["paid-8"], await ShownAsync($"show=unwritten&account={second.Id}"));
        Assert.Equal(["paid-6"], await ShownAsync($"show=unfinished&account={first.Id}"));

        // The asset, however it is written.
        Assert.Equal(["open-2"], await ShownAsync("asset=USDC"));
        Assert.Equal(["open-2"], await ShownAsync("asset=usdc"));
        Assert.Equal(["aside-1", "aside-3"], await ShownAsync("show=aside&asset=USDT"));
        Assert.Equal(["paid-7", "paid-2", "paid-5"], await ShownAsync("show=credited&asset=USDC"));
        Assert.Equal(["paid-7"], await ShownAsync("show=unwritten&asset=USDC"));
        Assert.Equal(["paid-6"], await ShownAsync("show=unfinished&asset=USDT"));

        // What the exchange said last.
        Assert.Equal(["open-4"], await ShownAsync("state=held"));
        Assert.Equal(["open-5"], await ShownAsync("state=failed"));
        Assert.Equal(["open-1", "open-2", "open-3"], await ShownAsync("state=Settled"));
        Assert.Equal(["aside-3"], await ShownAsync("show=aside&state=failed"));
        Assert.Equal(["paid-4"], await ShownAsync("show=credited&state=failed"));
        Assert.Equal(["paid-5"], await ShownAsync("show=credited&state=processing"));
        Assert.Equal(["paid-6"], await ShownAsync("show=credited&state=pending"));
        Assert.Equal(["paid-7", "paid-8"], await ShownAsync("show=unwritten&state=settled"));
        Assert.Equal(["paid-5"], await ShownAsync("show=unfinished&state=processing"));
        Assert.Empty(await ShownAsync("show=unfinished&state=settled"));
    }

    [Fact]
    public async Task The_two_days_of_first_read_are_whole_days_in_the_time_zone_of_the_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        // One deposit an hour, from the first hour of March 9 to the last hour of March 11, in UTC.
        var start = new DateTimeOffset(2026, 3, 9, 0, 30, 0, TimeSpan.Zero);
        host.Time.Now = start.AddHours(71);
        await using (var db = host.Database.CreateContext())
        {
            db.Deposits.AddRange(Enumerable.Range(0, 72).Select(hour => new DepositData
            {
                Id = $"row-hour-{hour:D2}",
                AccountId = account.Id,
                AccountKey = account.AccountKey,
                DepositId = $"hour-{hour:D2}",
                Asset = "USDT",
                Amount = 5m,
                State = DepositState.Settled,
                RawStatus = "ok",
                Timestamp = start.AddHours(hour),
                FirstSeen = start.AddHours(hour),
                LastSeen = start.AddHours(hour),
                Attribution = AttributionKind.Unmatched,
                Reason = "Nobody waited."
            }));
            await db.SaveChangesAsync();
        }
        async Task<(string Newest, string Oldest, int Count, DepositsViewModel Model, RenderedView Page)> ShownAsync(string query)
        {
            var (model, page) = await BrowseAsync(host, query + "&count=100");
            return (Ids(model)[0], Ids(model)[^1], model.Deposits.Count, model, page);
        }

        // No zone came with the address: the days are days of UTC, and the page says so.
        var utc = await ShownAsync("from=2026-03-10&to=2026-03-10");
        Assert.Equal(("hour-47", "hour-24", 24), (utc.Newest, utc.Oldest, utc.Count));
        Assert.Equal("UTC", utc.Model.TimeZone);
        Assert.Equal("UTC", utc.Page.TextOf("#FilterZone"));
        Assert.Equal(24, utc.Model.Total);

        // Tokyo is nine hours ahead: its March 10 starts at 15:00 UTC on March 9.
        var tokyo = await ShownAsync("from=2026-03-10&to=2026-03-10&timezone=Asia%2FTokyo");
        Assert.Equal(("hour-38", "hour-15", 24), (tokyo.Newest, tokyo.Oldest, tokyo.Count));
        Assert.Equal("Asia/Tokyo", tokyo.Model.TimeZone);
        Assert.Equal("Asia/Tokyo", tokyo.Page.TextOf("#FilterZone"));

        // New York is four hours behind in these days, after its clocks went forward on March 8.
        var newYork = await ShownAsync("from=2026-03-10&to=2026-03-10&timezone=America%2FNew_York");
        Assert.Equal(("hour-51", "hour-28", 24), (newYork.Newest, newYork.Oldest, newYork.Count));

        // One side alone, and both days of a range count.
        var since = await ShownAsync("from=2026-03-11");
        Assert.Equal(("hour-71", "hour-48", 24), (since.Newest, since.Oldest, since.Count));
        var until = await ShownAsync("to=2026-03-09");
        Assert.Equal(("hour-23", "hour-00", 24), (until.Newest, until.Oldest, until.Count));
        var range = await ShownAsync("from=2026-03-09&to=2026-03-10");
        Assert.Equal(("hour-47", "hour-00", 48), (range.Newest, range.Oldest, range.Count));

        // A zone nobody knows is not a reason to fail: the days are read in UTC, and the page says UTC.
        var unknown = await ShownAsync("from=2026-03-10&to=2026-03-10&timezone=Mars%2FOlympus");
        Assert.Equal(("hour-47", "hour-24", "UTC"), (unknown.Newest, unknown.Oldest, unknown.Model.TimeZone));

        // The form keeps the days as they were entered, and leaves the zone to the browser each time.
        Assert.Equal("2026-03-10", tokyo.Page.Attribute("#FilterFrom", "value"));
        Assert.Equal("2026-03-10", tokyo.Page.Attribute("#FilterTo", "value"));
        Assert.Equal("timezone", tokyo.Page.Attribute("#FilterTimeZone", "name"));
        Assert.True(string.IsNullOrEmpty(tokyo.Page.Attribute("#FilterTimeZone", "value")));
        Assert.NotNull(tokyo.Page.Attribute("#FilterTimeZone", "timezone"));
    }

    [Fact]
    public async Task While_no_day_narrows_the_list_the_browser_names_the_zone_and_without_scripts_it_is_utc()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var (model, page) = await BrowseAsync(host, "timezone=Asia%2FTokyo");

        // A zone alone narrows nothing and is not carried on.
        Assert.Null(model.TimeZone);
        Assert.False(model.Filtered);
        Assert.Equal(1, page.Count("#FilterZone span[timezone]"));
        Assert.Equal("", page.TextOf("#FilterZone span[timezone]"));
        Assert.Equal("UTC", page.TextOf("#FilterZone noscript"));
        Assert.False(LinkOf(page, "#ListAside").ContainsKey("timezone"));
    }

    [Theory]
    [InlineData("Europe/Berlin", 2026, 3, 29, "2026-03-28T23:00:00Z")]
    [InlineData("Europe/Berlin", 2026, 3, 30, "2026-03-29T22:00:00Z")]
    [InlineData("UTC", 2026, 3, 29, "2026-03-29T00:00:00Z")]
    // In 2019 Havana put its clocks forward at midnight: March 10 started at what would have been 00:00 and was 01:00.
    [InlineData("America/Havana", 2019, 3, 10, "2019-03-10T05:00:00Z")]
    [InlineData("America/Havana", 2019, 3, 11, "2019-03-11T04:00:00Z")]
    // And back from 01:00 to midnight: November 3 had two midnights and started at the first.
    [InlineData("America/Havana", 2019, 11, 3, "2019-11-03T04:00:00Z")]
    [InlineData("America/Havana", 2019, 11, 4, "2019-11-04T05:00:00Z")]
    public void A_day_starts_at_its_first_moment_in_the_zone_also_where_the_clocks_change_at_midnight(string zone, int year, int month, int day, string expected)
    {
        var start = UIExchangePayDepositsController.StartOfDay(new DateOnly(year, month, day), TimeZoneInfo.FindSystemTimeZoneById(zone));

        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), start);
    }

    [Fact]
    public async Task A_search_finds_the_deposits_of_an_invoice_and_a_deposit_by_the_exchange_s_id_only_when_exact()
    {
        await using var host = await TestHost.CreateAsync(database);
        await MixedAsync(host);
        async Task<string[]> ShownAsync(string query) => Ids((await BrowseAsync(host, query)).Model);

        // An invoice's id finds every deposit of the invoice, in the lists that hold deposits of invoices.
        Assert.Equal(["paid-2", "paid-3"], await ShownAsync("show=credited&searchText=inv-2"));
        Assert.Equal(["paid-8"], await ShownAsync("show=unwritten&searchText=inv-8"));
        Assert.Equal(["paid-5"], await ShownAsync("show=unfinished&searchText=inv-5"));
        // The exchange's id finds the deposit, in the list it is in. The other store's deposit of the same id is not this store's.
        Assert.Equal(["open-1"], await ShownAsync("searchText=open-1"));
        Assert.Equal(["aside-2"], await ShownAsync("show=aside&searchText=aside-2"));
        Assert.Equal(["paid-1"], await ShownAsync("show=credited&searchText=paid-1"));
        Assert.Equal(["paid-1"], await ShownAsync("show=credited&searchText=%20paid-1%20"));
        // Not a part of an id, not another case, not a transaction's id, not another store's invoice.
        Assert.Empty(await ShownAsync("show=credited&searchText=inv-"));
        Assert.Empty(await ShownAsync("show=credited&searchText=paid"));
        Assert.Empty(await ShownAsync("show=credited&searchText=INV-2"));
        Assert.Empty(await ShownAsync("show=credited&searchText=tx-paid-1"));
        Assert.Empty(await ShownAsync("show=credited&searchText=inv-other"));
        Assert.Empty(await ShownAsync("show=credited&searchText=%25"));
        Assert.Empty(await ShownAsync("show=credited&searchText=_nv-2"));

        // The other store finds its own deposits by the same ids, and none of this store's.
        var theirs = (await BrowseAsync(host, "show=credited&searchText=paid-1", Other)).Model;
        Assert.Equal(["inv-other"], theirs.Deposits.Select(d => d.InvoiceId).ToArray());
        Assert.Empty((await BrowseAsync(host, "show=credited&searchText=inv-2", Other)).Model.Deposits);
    }

    [Fact]
    public async Task A_search_that_finds_nothing_in_the_list_says_in_which_list_the_deposit_is()
    {
        await using var host = await TestHost.CreateAsync(database);
        await MixedAsync(host);

        // Searched under "To decide", the deposit of an invoice is under "With an invoice".
        var (model, page) = await BrowseAsync(host, "searchText=paid-3&asset=USDT");
        Assert.Empty(model.Deposits);
        Assert.Equal([DepositLists.Credited], model.FoundIn);
        Assert.Equal("With an invoice", page.TextOf("#FoundIn a"));
        var found = LinkOf(page, "#FoundIn a");
        // The link searches for the id alone: another filter could hide the deposit there too.
        Assert.Equal(("credited", "paid-3"), (found["show"], found["searchText"]));
        Assert.False(found.ContainsKey("asset"));
        Assert.Equal(["paid-3"], Ids((await BrowseAsync(host, "show=credited&searchText=paid-3")).Model));

        // From one of the two lists of waiting deposits the way is the same.
        Assert.Equal([DepositLists.Credited], (await BrowseAsync(host, "show=unwritten&searchText=inv-1")).Model.FoundIn);
        Assert.Equal([DepositLists.Open], (await BrowseAsync(host, "show=credited&searchText=open-3")).Model.FoundIn);
        var aside = await BrowseAsync(host, "show=credited&searchText=aside-1");
        Assert.Equal([DepositLists.Aside], aside.Model.FoundIn);
        Assert.Equal("Set aside", aside.Page.TextOf("#FoundIn a"));
        var open = await BrowseAsync(host, "show=aside&searchText=open-3");
        Assert.Equal("To decide", open.Page.TextOf("#FoundIn a"));
        Assert.False(LinkOf(open.Page, "#FoundIn a").ContainsKey("show"));

        // Found in the list that is shown, and hidden there by another filter: the same list, without that filter.
        var hidden = await BrowseAsync(host, "show=credited&searchText=paid-3&asset=USDC");
        Assert.Empty(hidden.Model.Deposits);
        Assert.Equal([DepositLists.Credited], hidden.Model.FoundIn);

        // Nowhere: the page says only that nothing matches.
        var nowhere = await BrowseAsync(host, "searchText=no-such-id");
        Assert.Empty(nowhere.Model.FoundIn);
        Assert.False(nowhere.Page.Has("#FoundIn"));
        Assert.Equal("No deposit in this list matches the filters. Clear filters", nowhere.Page.TextOf("#NoDeposits"));
        // And nothing of another store is pointed to.
        Assert.Empty((await BrowseAsync(host, "searchText=inv-other")).Model.FoundIn);
    }

    [Fact]
    public async Task Filters_work_together_and_the_lists_keep_their_whole_numbers()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await MixedAsync(host);

        var (model, page) = await BrowseAsync(host,
            $"show=credited&account={second.Id}&asset=USDT&state=settled&from=2026-02-27&to=2026-02-28&timezone=UTC");

        // Of the second account's settled USDT deposits with an invoice, the ones first read on those two days.
        Assert.Equal(["paid-3", "paid-8"], Ids(model));
        Assert.True(model.Filtered);
        Assert.Equal((second.Id, "USDT", DepositState.Settled, "2026-02-27", "2026-02-28", "UTC"),
            (model.Account, model.Asset, model.State, model.From, model.To, model.TimeZone));
        // The tabs count the whole lists, narrowed or not.
        Assert.Equal((5, 3, 8, 2, 2), (model.OpenCount, model.AsideCount, model.CreditedCount, model.UnwrittenCount, model.UnfinishedCount));
        Assert.Equal("With an invoice (8)", page.TextOf("#ListCredited"));
        Assert.Equal("To decide (5)", page.TextOf("#ListOpen"));
        // The list ends on this page, so the page knows how many match without counting.
        Assert.Equal(2, model.Total);
        Assert.Equal("Deposits in this list that match the filters: 2", page.TextOf("#FilteredTotal"));

        // One more filter, and one that excludes everything.
        Assert.Equal(["paid-8"], Ids((await BrowseAsync(host,
            $"show=credited&account={second.Id}&asset=USDT&state=settled&from=2026-02-27&to=2026-02-27&timezone=UTC")).Model));
        Assert.Equal(["paid-3"], Ids((await BrowseAsync(host, $"show=credited&account={second.Id}&searchText=inv-2")).Model));
        Assert.Empty((await BrowseAsync(host, $"show=credited&account={first.Id}&searchText=paid-3")).Model.Deposits);
    }

    [Fact]
    public async Task The_filter_bar_shows_what_the_list_is_narrowed_to_and_sends_it_with_the_list_and_the_page_size()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await MixedAsync(host);

        var (plain, plainPage) = await BrowseAsync(host, data: Accepting("USDT"));

        var form = plainPage.Part("#DepositFilter");
        Assert.Equal("get", form.Attribute("method"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits", form.Attribute("action"));
        // A form that only reads carries no token, and nothing the address does not need.
        Assert.Equal(["timezone"], form.Parts("input[type=hidden]").Select(i => i.Attribute("name")).ToArray());
        Assert.Equal(["account", "asset", "state", "from", "to", "searchText"],
            form.Parts("select, input:not([type=hidden])").Select(i => i.Attribute("name")).ToArray());
        Assert.Equal(["Every account", "First (Binance)", "Second (Kraken)"], form.TextsOf("#FilterAccount option"));
        Assert.Equal(["", first.Id, second.Id], form.Parts("#FilterAccount option").Select(o => o.Attribute("value")).ToArray());
        // The assets the store takes, and the ones the page shows a deposit of.
        Assert.Equal("Every asset", form.TextsOf("#FilterAsset option")[0]);
        Assert.Equal(["USDC", "USDT"], form.TextsOf("#FilterAsset option").Skip(1).Order().ToArray());
        Assert.Equal(["", "pending", "processing", "settled", "failed", "held"],
            form.Parts("#FilterState option").Select(o => o.Attribute("value")).ToArray());
        Assert.Equal(["Every state", "Not credited by the exchange yet", "Credited, not final yet", "Received", "Rejected or returned", "Held by the exchange"],
            form.TextsOf("#FilterState option"));
        Assert.Equal(0, form.Count("option[selected]"));
        Assert.Equal("date", form.Attribute("#FilterFrom", "type"));
        Assert.Equal("date", form.Attribute("#FilterTo", "type"));
        Assert.Contains("id", form.Attribute("#FilterSearch", "placeholder"));
        Assert.Equal("submit", form.Attribute("#FilterSubmit", "type"));
        Assert.False(plain.Filtered);
        Assert.False(plainPage.Has("#ClearFilters"));
        Assert.Equal(0, plainPage.Count("[data-filter-problem]"));

        var (model, page) = await BrowseAsync(host,
            $"show=aside&count=100&account={second.Id}&asset=usdc&state=SETTLED&from=2026-02-01&to=2026-03-01&searchText=aside-2&timezone=Europe%2FBerlin");

        form = page.Part("#DepositFilter");
        Assert.Equal(["aside-2"], Ids(model));
        Assert.Equal(["show=aside", "count=100", "timezone="],
            form.Parts("input[type=hidden]").Select(i => i.Attribute("name") + "=" + i.Attribute("value")).ToArray());
        Assert.Equal(second.Id, form.Attribute("#FilterAccount option[selected]", "value"));
        Assert.Equal("USDC", form.Attribute("#FilterAsset option[selected]", "value"));
        Assert.Equal("settled", form.Attribute("#FilterState option[selected]", "value"));
        Assert.Equal("2026-02-01", form.Attribute("#FilterFrom", "value"));
        Assert.Equal("2026-03-01", form.Attribute("#FilterTo", "value"));
        Assert.Equal("aside-2", form.Attribute("#FilterSearch", "value"));
        Assert.Equal("Europe/Berlin", page.TextOf("#FilterZone"));
        // Clearing keeps the list and the page size, and nothing else.
        var clear = LinkOf(page, "#ClearFilters");
        Assert.Equal(["count=100", "show=aside"], clear.Select(pair => pair.Key + "=" + pair.Value).Order().ToArray());
    }

    [Fact]
    public async Task The_lists_the_pager_and_the_page_sizes_carry_the_filters_and_each_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SeedAsync(host, account, 260, each: (i, row) => row.Asset = i % 2 == 0 ? "USDT" : "USDC");
        await SeedAsync(host, account, 130, "aside", (i, row) => row.SetAsideAt = row.FirstSeen);
        const string filters = "asset=USDT&state=settled&from=2026-02-01&to=2026-03-01&timezone=Europe%2FBerlin";
        var expected = new Dictionary<string, string>
        {
            ["account"] = account.Id, ["asset"] = "USDT", ["state"] = "settled", ["from"] = "2026-02-01", ["to"] = "2026-03-01",
            ["timezone"] = "Europe/Berlin"
        };
        void Carries(Dictionary<string, string> link, params (string Name, string Value)[] more)
        {
            var wanted = expected.Concat(more.Select(m => KeyValuePair.Create(m.Name, m.Value)))
                .Select(pair => pair.Key + "=" + pair.Value).Order().ToArray();
            Assert.Equal(wanted, link.Select(pair => pair.Key + "=" + pair.Value).Order().ToArray());
        }

        var (model, page) = await BrowseAsync(host, $"account={account.Id}&{filters}&count=100&skip=0&asset=USDC&bogus=1");

        // 130 of the 260 are USDT; the list of deposits to decide is counted narrowed.
        Assert.Equal((100, 130), (model.Deposits.Count, model.Total));
        Assert.All(model.Deposits, d => Assert.Equal("USDT", d.Asset));
        // Another list: the filters and the page size, from the first page.
        Carries(LinkOf(page, "#ListAside"), ("show", "aside"), ("count", "100"));
        Carries(LinkOf(page, "#ListCredited"), ("show", "credited"), ("count", "100"));
        Carries(LinkOf(page, "#ListOpen"), ("count", "100"));
        // The next page and another page size: everything else stays. What the address held beside it stays in the address.
        var next = LinkOf(page, Next);
        Assert.Equal("1", next["bogus"]);
        next.Remove("bogus");
        Carries(next, ("count", "100"), ("skip", "100"));
        var size = LinkOf(page, Size(50));
        size.Remove("bogus");
        Carries(size, ("count", "50"), ("skip", "0"));

        // On the next page of another list, back and forth.
        var (aside, asidePage) = await BrowseAsync(host, $"show=aside&account={account.Id}&{filters}&skip=50");
        Assert.Equal((50, 50), (aside.Skip, aside.Deposits.Count));
        Assert.All(aside.Deposits, d => Assert.NotNull(d.SetAsideAt));
        Carries(LinkOf(asidePage, Prev), ("show", "aside"), ("count", "50"), ("skip", "0"));
        Carries(LinkOf(asidePage, Next), ("show", "aside"), ("count", "50"), ("skip", "100"));
        Carries(LinkOf(asidePage, "#ListOpen"));

        // The form leads to the first page of the same list with the same size.
        var (_, sized) = await BrowseAsync(host, $"show=aside&count=250&skip=100&{filters}");
        Assert.Equal(["show=aside", "count=250", "timezone="],
            sized.Parts("#DepositFilter input[type=hidden]").Select(i => i.Attribute("name") + "=" + i.Attribute("value")).ToArray());
    }

    [Fact]
    public async Task A_list_longer_than_it_pages_ends_at_its_reach_and_says_how_to_see_older_deposits()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reach = ListPagerViewModel.Reach;
        await SeedAsync(host, account, reach + 120, "long", (_, row) => row.SetAsideAt = row.FirstSeen);
        static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var (model, page) = await BrowseAsync(host, "show=aside");
        Assert.Equal((0, reach + 120, false), (model.Skip, model.Total, model.AtReach));
        Assert.False(page.Has("#DepositsReach"));
        // The page before the last one leads to the reach.
        (model, page) = await BrowseAsync(host, $"show=aside&skip={reach - 50}");
        Assert.Equal((reach - 50, false), (model.Skip, model.AtReach));
        Assert.Equal(Number(reach), LinkOf(page, Next)["skip"]);

        // An address that asks for a page further back is taken as the last page the list leads to. That
        // page offers no "Next", which would lead to itself, and says how to see older deposits. It is
        // the same for a list that was counted and for a narrowed one that was not.
        foreach (var list in new[] { "show=aside", "show=aside&asset=USDT" })
        foreach (var skip in new[] { reach, reach + 50, int.MaxValue })
        {
            (model, page) = await BrowseAsync(host, $"{list}&skip={skip}");
            Assert.Equal((reach, 50, true), (model.Skip, model.Deposits.Count, model.AtReach));
            Assert.Null(model.Total);
            Assert.Equal("long-0120", Ids(model)[0]);
            Assert.False(page.Has(Next));
            Assert.Equal(Number(reach - 50), LinkOf(page, Prev)["skip"]);
            Assert.Equal($"This list is paged through its newest {reach + 50} rows. Narrow it with the filters to see older ones.",
                page.TextOf("#DepositsReach"));
        }

        // The page size counts from the same place, and the sentence names the last row the page shows.
        (model, page) = await BrowseAsync(host, $"show=aside&skip={reach}&count=100");
        Assert.Equal((reach, 100, true), (model.Skip, model.Deposits.Count, model.AtReach));
        Assert.Equal($"This list is paged through its newest {reach + 100} rows. Narrow it with the filters to see older ones.",
            page.TextOf("#DepositsReach"));

        // The list ends on the page at its reach when no deposit is older than its rows: nothing to say.
        (model, page) = await BrowseAsync(host, $"show=aside&skip={reach}&count=250");
        Assert.Equal((reach, 120, false, reach + 120), (model.Skip, model.Deposits.Count, model.AtReach, model.Total));
        Assert.False(page.Has("#DepositsReach"));
        Assert.False(page.Has(Next));

        // Narrowed to one deposit by its id the list is short again, and so is a list that never was long.
        (model, page) = await BrowseAsync(host, $"show=aside&searchText=long-0001&skip={reach}");
        Assert.Equal(("long-0001", false), (Assert.Single(Ids(model)), model.AtReach));
        Assert.False(page.Has("#DepositsReach"));
        (model, page) = await BrowseAsync(host, $"skip={int.MaxValue}");
        Assert.Equal((0, 0, false), (model.Skip, model.Deposits.Count, model.AtReach));
        Assert.False(page.Has("#DepositsReach"));
    }

    [Fact]
    public async Task A_narrowed_list_is_counted_where_that_is_cheap_and_paged_without_a_number_where_it_is_not()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SeedAsync(host, account, 120, "open", (i, row) => row.Asset = i % 2 == 0 ? "USDT" : "USDC");
        await SeedAsync(host, account, 240, "paid", (i, row) =>
        {
            row.Asset = i % 2 == 0 ? "USDT" : "USDC";
            Credit(row, $"inv-{i:D4}");
        });
        await SeedAsync(host, account, 240, "aside", (i, row) =>
        {
            row.Asset = i % 2 == 0 ? "USDT" : "USDC";
            row.SetAsideAt = row.FirstSeen;
        });

        // The deposits that wait are few: narrowed, they are counted, and the pager says how many there are.
        var (open, openPage) = await BrowseAsync(host, "asset=USDT");
        Assert.Equal((50, 60), (open.Deposits.Count, open.Total));
        Assert.Equal("Deposits in this list that match the filters: 60", openPage.TextOf("#FilteredTotal"));
        Assert.Contains("1 – 50, Total: 60", openPage.TextOf("#DepositPages"));
        Assert.Equal("50", LinkOf(openPage, Next)["skip"]);

        foreach (var list in new[] { DepositLists.Credited, DepositLists.Aside })
        {
            var prefix = list == DepositLists.Credited ? "paid" : "aside";
            // The two lists that only grow are not counted narrowed: the page knows that more follow, not how many.
            var (first, firstPage) = await BrowseAsync(host, $"show={list}&asset=USDT");
            Assert.Equal(50, first.Deposits.Count);
            Assert.Null(first.Total);
            Assert.Equal($"{prefix}-0240", Ids(first)[0]);
            Assert.False(firstPage.Has("#FilteredTotal"));
            Assert.Contains("1 – 50", firstPage.TextOf("#DepositPages"));
            Assert.DoesNotContain("Total", firstPage.TextOf("#DepositPages"));
            Assert.Equal("50", LinkOf(firstPage, Next)["skip"]);
            Assert.False(firstPage.Has(Prev));
            // The whole list is still counted on its tab.
            Assert.Equal(240, list == DepositLists.Credited ? first.CreditedCount : first.AsideCount);

            // The page on which the list ends knows the number: what came before, and what it shows.
            var (last, lastPage) = await BrowseAsync(host, $"show={list}&asset=USDT&skip=100");
            Assert.Equal((20, 120), (last.Deposits.Count, last.Total));
            Assert.Equal($"{prefix}-0002", Ids(last)[^1]);
            Assert.False(lastPage.Has(Next));
            Assert.Equal("50", LinkOf(lastPage, Prev)["skip"]);
            Assert.Equal("Deposits in this list that match the filters: 120", lastPage.TextOf("#FilteredTotal"));

            // A page that the list exactly fills is not the end as far as the page can tell without counting: it is,
            // when the one deposit more that it asked for did not come.
            var (full, fullPage) = await BrowseAsync(host, $"show={list}&asset=USDT&skip=70");
            Assert.Equal((50, 120), (full.Deposits.Count, full.Total));
            Assert.False(fullPage.Has(Next));

            // Behind the end of a list that was not counted there is nothing to show, and a way back.
            var (behind, behindPage) = await BrowseAsync(host, $"show={list}&asset=USDT&skip=500");
            Assert.Empty(behind.Deposits);
            Assert.Null(behind.Total);
            Assert.Equal("The list ends before this page. Back to the first page", behindPage.TextOf("#NoDeposits"));
            var back = LinkOf(behindPage, "#FirstPage");
            Assert.Equal((list, "USDT"), (back["show"], back["asset"]));
            Assert.False(back.ContainsKey("skip"));

            // A search is two looks into an index, so its result is counted in these lists too.
            var (searched, _) = await BrowseAsync(host, $"show={list}&searchText={prefix}-0100");
            Assert.Equal((1, 1), (searched.Deposits.Count, searched.Total));
        }

        // Counted, a narrowed list is never opened behind its end.
        var (clamped, _) = await BrowseAsync(host, "asset=USDT&skip=500");
        Assert.Equal((50, 10), (clamped.Skip, clamped.Deposits.Count));
    }

    [Theory]
    [InlineData("account=no-such-account")]
    [InlineData("asset=NOSUCH")]
    [InlineData("asset=%27%3B%20DROP%20TABLE%20x%3B--")]
    [InlineData("state=paid")]
    [InlineData("state=2")]
    [InlineData("state=-1")]
    [InlineData("state=Settled%2CFailed")]
    [InlineData("account=&asset=&state=&from=&to=&searchText=&timezone=")]
    [InlineData("searchText=%20%20")]
    [InlineData("show=nonsense&skip=many&count=lots")]
    [InlineData("timezone=x")]
    public async Task A_value_the_page_does_not_know_is_left_out_and_the_whole_list_is_shown(string query)
    {
        await using var host = await TestHost.CreateAsync(database);
        await MixedAsync(host);

        var (model, page) = await BrowseAsync(host, query);

        Assert.Equal(["open-1", "open-2", "open-3", "open-4", "open-5"], Ids(model));
        Assert.False(model.Filtered);
        Assert.False(page.Has("#ClearFilters"));
        Assert.Equal(0, page.Count("[data-filter-problem]"));
        Assert.Equal(0, page.Count("#DepositFilter option[selected]"));
        // What was left out is not handed on to another list.
        Assert.Empty(LinkOf(page, "#ListCredited").Keys.Except(["show"]));
    }

    [Fact]
    public async Task An_account_of_another_store_narrows_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        await MixedAsync(host);
        var theirs = (await host.Accounts.ListAsync(Other)).Single();

        var (model, page) = await BrowseAsync(host, $"account={theirs.Id}");

        Assert.Equal(5, model.Deposits.Count);
        Assert.Null(model.Account);
        Assert.DoesNotContain("Elsewhere", page.Text);
    }

    [Fact]
    public async Task What_a_person_typed_and_the_page_cannot_use_is_said_and_never_fails_the_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        await MixedAsync(host);

        // A day that is none: said, left out, and the other day still counts.
        var (day, dayPage) = await BrowseAsync(host, "from=yesterday&to=2026-02-28&timezone=UTC");
        Assert.Equal(["open-2", "open-3", "open-4", "open-5"], Ids(day));
        Assert.Equal((null, "2026-02-28"), (day.From, day.To));
        Assert.Equal(["\"yesterday\" is not a day, so the list is not narrowed by it. A day is written like 2026-01-31."],
            dayPage.TextsOf("[data-filter-problem]"));
        Assert.Equal("", dayPage.Attribute("#FilterFrom", "value") ?? "");
        foreach (var none in new[] { "2026-02-30", "2026-13-01", "28.02.2026", "02/28/2026", "2026-02-28T10:00", "0", "<script>" })
        {
            var (model, page) = await BrowseAsync(host, "to=" + Uri.EscapeDataString(none));
            Assert.Equal(5, model.Deposits.Count);
            Assert.False(model.Filtered);
            Assert.Equal(1, page.Count("[data-filter-problem]"));
        }
        // What was typed is shown as text, and no more of it than fits a line.
        var (_, hostile) = await BrowseAsync(host, "from=" + Uri.EscapeDataString("<script>alert(1)</script>" + new string('x', 500)));
        Assert.DoesNotContain("<script>alert", hostile.Html);
        Assert.True(hostile.TextOf("[data-filter-problem]").Length < 200);

        // The first day after the last: no deposit can match, and the page says why.
        var (crossed, crossedPage) = await BrowseAsync(host, "from=2026-03-01&to=2026-02-01");
        Assert.Empty(crossed.Deposits);
        Assert.Equal(["The first day is after the last day, so no deposit can match."], crossedPage.TextsOf("[data-filter-problem]"));
        Assert.True(crossedPage.Has("#ClearFiltersEmpty"));

        // The ends of the calendar, in a zone ahead of UTC and in one behind it.
        foreach (var query in new[]
                 {
                     "from=0001-01-01&timezone=Asia%2FTokyo", "to=0001-01-01&timezone=Asia%2FTokyo", "from=9999-12-31&timezone=America%2FNew_York",
                     "to=9999-12-31&timezone=America%2FNew_York", "from=0001-01-01&to=9999-12-31", "from=0001-01-01&to=9999-12-31&timezone=Asia%2FTokyo"
                 })
        {
            var (model, page) = await BrowseAsync(host, query);
            Assert.True(page.Has("#DepositFilter"));
            Assert.True(model.Deposits.Count is 0 or 5);
        }

        // A text longer than any id is not searched for.
        var (longText, longPage) = await BrowseAsync(host, "searchText=" + new string('a', UIExchangePayDepositsController.MaxSearchLength + 1));
        Assert.Equal(5, longText.Deposits.Count);
        Assert.False(longText.Filtered);
        Assert.Equal(["The text to search for is longer than any id, so the list is not searched for it."], longPage.TextsOf("[data-filter-problem]"));
        var (longest, _) = await BrowseAsync(host, "searchText=" + new string('a', UIExchangePayDepositsController.MaxSearchLength));
        Assert.True(longest.Filtered);
        Assert.Empty(longest.Deposits);
    }

    [Fact]
    public async Task An_empty_list_says_whether_it_is_empty_or_only_narrowed_to_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, _) = await MixedAsync(host);

        // Narrowed to nothing: said so, with the way out. The filters stay in the form.
        foreach (var list in DepositLists.All)
        {
            var (model, page) = await BrowseAsync(host, $"show={list}&asset=USDC&state=held&account={first.Id}");
            Assert.Empty(model.Deposits);
            Assert.Equal(0, model.Total);
            Assert.False(page.Has("#DepositRows"));
            Assert.Equal("No deposit in this list matches the filters. Clear filters", page.TextOf("#NoDeposits"));
            var clear = LinkOf(page, "#ClearFiltersEmpty");
            Assert.Equal(list == DepositLists.Open ? [] : ["show"], clear.Keys.ToArray());
            Assert.Equal("USDC", page.Attribute("#FilterAsset option[selected]", "value"));
            Assert.Equal(0, page.Count("#DepositPages a"));
        }

        // Empty by itself: what the list would hold, and nothing to clear.
        await using (var db = host.Database.CreateContext())
            await db.Deposits.Where(d => d.SetAsideAt != null).ExecuteDeleteAsync();
        var (empty, emptyPage) = await BrowseAsync(host, "show=aside");
        Assert.Empty(empty.Deposits);
        Assert.Equal("No deposit was set aside.", emptyPage.TextOf("#NoDeposits"));
        Assert.False(emptyPage.Has("#ClearFiltersEmpty"));
        Assert.True(emptyPage.Has("#DepositFilter"));
    }

    // ---- Reading an account on request ----------------------------------------------------------------

    [Fact]
    public async Task What_can_be_read_are_accounts_with_a_working_key_and_assets_invoices_can_hold()
    {
        await using var host = await TestHost.CreateAsync(database);
        var working = await host.AddAccountAsync(Store, label: "Working",
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        var disabled = await host.AddAccountAsync(Store, label: "Disabled", enabled: false);
        var rejected = await host.AddAccountAsync(Store, label: "Rejected");
        await host.AddAccountAsync(Other, label: "Elsewhere");
        // One asset because an earlier invoice asked for it, one because the store has settings for it.
        var reservation = await host.ReserveAsync(Store, "inv-1", "USDC");
        await host.Reservations.ReleaseAsync(reservation.Id);
        rejected.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.Reader.ReadAsync(new HistoryRead(rejected.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"])));

        var model = await ListAsync(host, data: Accepting("USDT"));

        Assert.Equal(["Working", "Disabled"], model.LookAccounts.Select(a => a.Label).ToArray());
        Assert.Equal(working.Id, model.LookAccounts[0].Id);
        Assert.Equal(disabled.Id, model.LookAccounts[1].Id);
        Assert.Equal(["USDT", "USDC"], model.LookAssets.OrderBy(a => a == "USDT" ? 0 : 1).ToArray());
        Assert.True(model.CanLook);
    }

    [Fact]
    public async Task Reading_an_account_finds_a_payment_that_came_after_the_watching_ended()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.SetStage("inv-1", InvoiceStage.Expired);
        // Two days after BTCPay Server stopped watching the invoice the payer sends the money after all.
        host.Time.Now = reservation.LateUntil.AddDays(2);
        account.Exchange.Put(host.Deposit("dep-late", 25m, timestamp: host.Now.AddHours(-3)));
        Assert.Equal(0, await host.WatchAsync());
        var before = Reads(account);
        Assert.Empty(await host.AllDepositsAsync());
        var controller = Controller(host);

        var result = await controller.Look(account.Id, "usdt", 1);

        Pages.Redirect(result, "Deposits");
        Assert.Equal("\"Main account\" was read for USDT over the last 24 hours. Deposits found: 1. New here: 1. Matched to an invoice by the usual rules: 0.",
            Pages.StatusText(controller));
        Assert.Equal(before + 1, Reads(account));
        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(host.Now.AddDays(-1), query.From);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(["USDT"], query.Assets!.ToArray());

        var deposit = await host.DepositAsync("dep-late");
        Assert.Null(deposit.InvoiceId);
        Assert.Empty(host.Payments.Added);
        var row = Assert.Single((await ListAsync(host)).Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal(NobodyWaited, row.Reason);

        // The page of the deposit offers the invoice that asked for the asset on this account.
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.CanAssign);
        Assert.Null(page.Obstacle);
        Assert.True(page.CanRead);
        var candidate = Assert.Single(page.Candidates);
        Assert.Equal("inv-1", candidate.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, candidate.Stage);
        Assert.Equal(reservation.From, candidate.AskedAt);
        Assert.True(candidate.SameAccount);
        Assert.NotNull(candidate.NetworkName);
    }

    [Fact]
    public async Task A_read_credits_by_the_usual_rules_what_arrived_while_its_invoice_was_watched()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        // The server was not running while the payment came in and the invoice ran out.
        var paidAt = host.Now.AddMinutes(5);
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.Time.Now = reservation.LateUntil.AddDays(1);
        account.Exchange.Put(host.Deposit("dep-missed", 25m, timestamp: paidAt));
        var controller = Controller(host);

        Pages.Redirect(await controller.Look(account.Id, "USDT", 3), "Deposits");

        Assert.Contains("over the last 3 days. Deposits found: 1. New here: 1. Matched to an invoice by the usual rules: 1.", Pages.StatusText(controller));
        var deposit = await host.DepositAsync("dep-missed");
        Assert.Equal("inv-1", deposit.InvoiceId);
        Assert.False(deposit.AssignedManually);
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Empty((await ListAsync(host)).Deposits);
        Assert.Single((await ListAsync(host, "credited")).Deposits);
    }

    [Fact]
    public async Task A_read_that_finds_nothing_says_so()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.Put(host.Deposit("dep-old", 25m, timestamp: host.Now.AddDays(-10)));
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", 7), "Deposits");

        Assert.Equal("\"Main account\" reports no USDT deposit in the last 7 days.", Pages.StatusText(controller));
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Equal(host.Now.AddDays(-7), account.Exchange.DepositQueries[^1].From);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(30)]
    public async Task Every_period_on_offer_can_be_read(int days)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.Put(host.Deposit("dep-1", 25m, timestamp: host.Now.AddDays(-days).AddMinutes(1)));
        account.Exchange.Put(host.Deposit("dep-before", 25m, timestamp: host.Now.AddDays(-days).AddMinutes(-1)));
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", days), "Deposits");

        Assert.Contains("Deposits found: 1.", Pages.StatusText(controller));
        Assert.Equal("dep-1", Assert.Single(await host.AllDepositsAsync()).DepositId);
    }

    [Fact]
    public async Task A_read_needs_an_account_an_asset_and_a_period_from_the_list()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var theirs = await host.AddAccountAsync(Other);
        var store = Accepting("USDT");
        const string choose = "Choose the account, the asset and the period to read.";

        foreach (var (accountId, asset, days) in new[] { ((string?)null, (string?)"USDT", 1), (" ", "USDT", 1), (account.Id, null, 1), (account.Id, " ", 1),
                     (account.Id, "USDT", 0), (account.Id, "USDT", 2), (account.Id, "USDT", 365), (account.Id, "USDT", -1) })
        {
            var controller = Controller(host, data: store);
            Pages.Redirect(await controller.Look(accountId, asset, days), "Deposits");
            Assert.Equal(choose, Pages.StatusText(controller));
        }
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look("no-such-account", "USDT", 1));
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(theirs.Id, "USDT", 1));
        // An asset no invoice of the store can hold a payment for is not read.
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(account.Id, "BTC", 1));
        Assert.IsType<NotFoundResult>(await Controller(host, data: store).Look(account.Id, "NOSUCHASSET", 1));
        Assert.IsType<NotFoundResult>(await Controller(host).Look(account.Id, "USDT", 1));

        Assert.Equal(0, Reads(account));
        Assert.Equal(0, Reads(theirs));
    }

    [Fact]
    public async Task An_account_whose_key_was_rejected_is_not_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.");
        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"])));
        Assert.NotNull((await host.AccountRowAsync(account.Id)).AuthFailedAt);
        var before = Reads(account);
        var controller = Controller(host, data: Accepting("USDT"));

        Pages.Redirect(await controller.Look(account.Id, "USDT", 1), "Deposits");

        Assert.Equal("\"Main account\" can't be read: its key does not work. Check the key on the account's page first.", Pages.StatusText(controller));
        Assert.Equal(before, Reads(account));
        Assert.Empty((await ListAsync(host, data: Accepting("USDT"))).LookAccounts);
    }

    [Fact]
    public async Task A_read_the_exchange_refuses_says_why_and_shows_no_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.TooManyRequests, "-1003",
            $"Too many requests for key {account.ApiKey}.");
        var controller = Controller(host, data: Accepting("USDT"));

        var result = await controller.Look(account.Id, "USDT", 1);

        Pages.Redirect(result, "Deposits");
        var text = Pages.StatusText(controller);
        Assert.StartsWith("\"Main account\" could not be read: ", text);
        Assert.Contains("Too many requests", text);
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(controller, result));
        Assert.Empty(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task A_read_the_exchange_does_not_answer_ends_with_a_warning()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        account.Exchange.Put(host.Deposit("dep-1", 25m));
        account.Exchange.BeforeRead = (_, token) => Task.Delay(Timeout.Infinite, token);
        var controller = Controller(host, data: Accepting("USDT"));
        controller.ExchangeTimeout = TimeSpan.FromMilliseconds(100);

        Pages.Redirect(await controller.Look(account.Id, "USDT", 1), "Deposits");

        Assert.Equal("\"Main account\" did not answer in time, so the list may be incomplete. Try again, or choose a shorter period.",
            Pages.Warning(controller));
        Assert.Empty(await host.AllDepositsAsync());
        // A slow answer is not a rejected key: the account can be read again.
        Assert.Null((await host.AccountRowAsync(account.Id)).AuthFailedAt);
        account.Exchange.BeforeRead = null;
        var again = Controller(host, data: Accepting("USDT"));
        Pages.Redirect(await again.Look(account.Id, "USDT", 1), "Deposits");
        Assert.Contains("Deposits found: 1.", Pages.StatusText(again));
    }

    // ---- The page of one deposit ------------------------------------------------------------------

    [Theory]
    [InlineData(DepositState.Pending, "has not finished this deposit yet")]
    [InlineData(DepositState.Processing, "has not finished this deposit yet")]
    [InlineData(DepositState.Held, "is holding this deposit")]
    [InlineData(DepositState.Failed, "rejected or returned this deposit")]
    public async Task A_deposit_that_is_not_final_says_why_it_cannot_be_credited_yet(DepositState state, string why)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: state);

        var page = await OpenAsync(host, deposit.Id);

        Assert.False(page.CanAssign);
        Assert.Contains(why, page.Obstacle);
        Assert.True(page.CanRead);
        Assert.Equal(state, page.Deposit.State);

        // The form is not on the page, and a request that arrives anyway is refused.
        var controller = Controller(host);
        var redirect = Pages.Redirect(await controller.Assign(deposit.Id, "inv-1", true), "Deposit");
        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Contains(why, Pages.StatusText(controller));
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task Only_invoices_of_the_store_that_still_exist_and_take_the_asset_are_offered()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        foreach (var invoiceId in new[] { "inv-gone", "inv-moved", "inv-no-usdt", "inv-good" })
        {
            var reservation = await host.ReserveAsync(Store, invoiceId);
            await host.Reservations.ReleaseAsync(reservation.Id);
            host.Advance(TimeSpan.FromHours(1));
        }
        host.Invoices.Remove("inv-gone");
        host.Invoices.Set((await host.Invoices.GetAsync("inv-moved"))! with { StoreId = Other });
        host.Invoices.Set((await host.Invoices.GetAsync("inv-no-usdt"))! with { PaymentMethodIds = [ExchangePayAssets.IdOf("ETH")] });
        host.Invoices.Set((await host.Invoices.GetAsync("inv-good"))! with
        {
            Stage = InvoiceStage.Expired, Price = 25m, Currency = "USD", CreatedAt = host.Now.AddHours(-1)
        });
        host.Advance(TimeSpan.FromDays(3));
        var deposit = await StrayAsync(host, account);
        Assert.Null(deposit.InvoiceId);

        var page = await OpenAsync(host, deposit.Id);

        var candidate = Assert.Single(page.Candidates);
        Assert.Equal("inv-good", candidate.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, candidate.Stage);
        Assert.Equal(25m, candidate.Price);
        Assert.Equal("USD", candidate.Currency);
        Assert.NotNull(candidate.CreatedAt);
        Assert.Null(candidate.ExpectedAmount);
    }

    [Fact]
    public async Task A_credited_deposit_shows_its_invoice_and_offers_no_decision()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1");

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasOwner);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanAssign);
        Assert.Null(page.Obstacle);
        Assert.Empty(page.Candidates);

        var controller = Controller(host);
        host.OpenInvoice(Store, "inv-2");
        Pages.Redirect(await controller.Assign(deposit.Id, "inv-2", true), "Deposit");
        Assert.Equal("The deposit already belongs to invoice inv-1.", Pages.StatusText(controller));
        var aside = Controller(host);
        Pages.Redirect(await aside.SetAside(deposit.Id, true), "Deposit");
        Assert.Equal("Nothing was changed: the deposit belongs to invoice inv-1.", Pages.StatusText(aside));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.SetAsideAt);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_credited_deposit_stays_visible_after_its_account_was_removed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);

        var page = await OpenAsync(host, deposit.Id);

        Assert.Null(page.Deposit.AccountLabel);
        Assert.Null(page.Deposit.AccountId);
        Assert.Equal("Binance", page.Deposit.ExchangeName);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanRead);
        Assert.Single((await ListAsync(host, "credited")).Deposits);
        var controller = Controller(host);
        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The exchange can't be asked: this store has no account with a working key for this deposit.", Pages.StatusText(controller));
    }

    // ---- Crediting by hand ------------------------------------------------------------------------

    [Fact]
    public async Task Choosing_an_invoice_first_shows_what_is_about_to_happen_and_writes_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.Invoices.Set(host.OpenInvoice(Store, "inv-1") with
        {
            Stage = InvoiceStage.Expired, Price = 24.5m, Currency = "EUR", CreatedAt = host.Now.AddDays(-1)
        });
        var deposit = await StrayAsync(host, account);
        var controller = Controller(host);

        var result = await controller.Assign(deposit.Id, "  inv-1 ");

        Assert.Equal("/Views/ExchangePay/AssignDeposit.cshtml", Pages.ViewName(result));
        var model = Pages.Model<AssignDepositViewModel>(result);
        Assert.Equal(Store, model.StoreId);
        Assert.Equal("inv-1", model.InvoiceId);
        Assert.Equal(InvoiceStage.Expired, model.Stage);
        Assert.Equal(24.5m, model.Price);
        Assert.Equal("EUR", model.Currency);
        Assert.Equal(host.Now.AddDays(-1), model.CreatedAt);
        Assert.Equal(deposit.Id, model.Deposit.Id);
        Assert.Equal(25m, model.Deposit.Amount);
        Assert.Equal("Main account", model.Deposit.AccountLabel);
        Assert.Equal("", Pages.StatusText(controller));

        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Empty(host.Payments.Logs);
        var row = await host.DepositAsync("dep-1");
        Assert.Null(row.InvoiceId);
        Assert.False(row.AssignedManually);
    }

    [Fact]
    public async Task Confirming_credits_the_deposit_to_the_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, amount: 25.50m);
        var controller = Controller(host);

        var result = await ConfirmAsync(controller, host, deposit.Id, "inv-1");

        var redirect = Pages.Redirect(result, "Deposit");
        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal(Store, redirect.RouteValues["storeId"]);
        Assert.Equal("25.5 USDT was credited to invoice inv-1.", Pages.StatusText(controller));
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(25.5m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.True(payment.Details.AssignedManually);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.True(row.AssignedManually);

        Assert.Empty((await ListAsync(host)).Deposits);
        var credited = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.True(credited.AssignedManually);
        Assert.Equal("inv-1", credited.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.HasOwner);
        Assert.False(page.CanAssign);
    }

    [Fact]
    public async Task A_confirmation_that_does_not_carry_what_the_page_showed_shows_the_page_again_and_credits_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var invoice = host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        var first = Controller(host);
        var firstResult = await first.Assign(deposit.Id, "inv-1");
        var asked = Pages.Model<AssignDepositViewModel>(firstResult);
        Assert.Equal("25 " + invoice.Stage, asked.Shown);
        // The form that confirms posts back what the page showed.
        var rendered = await ViewRenderer.Default.RenderAsync(first, nameof(UIExchangePayDepositsController.Assign), firstResult);
        Assert.Equal(asked.Shown, rendered.Attribute("#ConfirmAssignForm input[name=shown]", "value"));
        Assert.Equal("true", rendered.Attribute("#ConfirmAssignForm input[name=confirmed]", "value"));

        // A request made up without the page, and requests that carry something else than the page showed.
        foreach (var shown in new[] { null, "", "25", "24 " + asked.Stage, asked.Shown + " ", asked.Shown.ToLowerInvariant() })
        {
            var controller = Controller(host);
            var again = await controller.Assign(deposit.Id, "inv-1", true, shown);
            Assert.Equal("/Views/ExchangePay/AssignDeposit.cshtml", Pages.ViewName(again));
            Assert.Equal(asked.Shown, Pages.Model<AssignDepositViewModel>(again).Shown);
            Assert.Equal(AssignDepositViewModel.ChangedText, Pages.StatusText(controller));
        }
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);

        // The exchange corrects the amount after the page was shown: the page comes again with the new one.
        await using (var db = database.CreateContext())
            Assert.Equal(1, await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Amount, 26m)));
        var corrected = Controller(host);
        var afterAmount = Pages.Model<AssignDepositViewModel>(await corrected.Assign(deposit.Id, "inv-1", true, asked.Shown));
        Assert.Equal(26m, afterAmount.Deposit.Amount);
        Assert.Equal(AssignDepositViewModel.ChangedText, Pages.StatusText(corrected));
        // The invoice expires after that page was shown: the same.
        host.Invoices.Set(invoice with { Stage = InvoiceStage.Expired });
        var expired = Controller(host);
        var afterStage = Pages.Model<AssignDepositViewModel>(await expired.Assign(deposit.Id, "inv-1", true, afterAmount.Shown));
        Assert.Equal(InvoiceStage.Expired, afterStage.Stage);
        Assert.Equal(AssignDepositViewModel.ChangedText, Pages.StatusText(expired));
        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);

        // Confirmed as the page shows it now, the deposit is credited.
        var confirmed = Controller(host);
        Pages.Redirect(await confirmed.Assign(deposit.Id, "inv-1", true, afterStage.Shown), "Deposit");
        Assert.Equal("26 USDT was credited to invoice inv-1.", Pages.StatusText(confirmed));
        Assert.Equal("inv-1", (await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task An_invoice_that_cannot_be_credited_is_named_as_such_and_nothing_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Other, "inv-other");
        host.OpenInvoice(Store, "inv-eth", "ETH");
        var deposit = await StrayAsync(host, account);
        const string choose = "Choose an invoice from the list or enter its id.";
        const string unknown = "This store has no invoice with the id you entered. Copy the id from the invoice's page.";
        var cases = new (string? InvoiceId, string Expected)[]
        {
            (null, choose),
            ("   ", choose),
            ("inv-none", unknown),
            ("inv-other", unknown),
            (new string('x', UIExchangePayDepositsController.MaxInvoiceIdLength + 1), unknown),
            ("inv-eth", "Invoice inv-eth can't be paid with USDT through ExchangePay, so this deposit can't be credited to it.")
        };

        foreach (var confirmed in new[] { false, true })
        foreach (var (invoiceId, expected) in cases)
        {
            var controller = Controller(host);
            var redirect = Pages.Redirect(await controller.Assign(deposit.Id, invoiceId, confirmed), "Deposit");
            Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
            Assert.Equal(expected, Pages.StatusText(controller));
        }

        Assert.Equal(0, host.Payments.AddCalls);
        Assert.Null((await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task When_the_invoice_cannot_take_the_payment_the_page_says_so_and_the_deposit_waits_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.UnavailableInvoices.Add("inv-1");
        var controller = Controller(host);

        Pages.Redirect(await ConfirmAsync(controller, host, deposit.Id, "inv-1"), "Deposit");

        Assert.Equal("The deposit was not credited: Invoice inv-1 can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay.",
            Pages.StatusText(controller));
        var row = Assert.Single((await ListAsync(host)).Deposits);
        Assert.Equal(deposit.Id, row.Id);
        Assert.Equal("Crediting it to an invoice by hand failed, so it waits for a decision again.", row.Reason);
        Assert.True((await OpenAsync(host, deposit.Id)).CanAssign);
    }

    [Fact]
    public async Task When_writing_the_payment_ends_in_an_error_the_page_says_that_the_deposit_is_the_invoices_without_a_payment_on_record()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        host.Payments.Failure = new InvalidOperationException("The database is not reachable.");
        var controller = Controller(host);

        Pages.Redirect(await ConfirmAsync(controller, host, deposit.Id, "inv-1"), "Deposit");

        host.Payments.Failure = null;
        Assert.Equal("The deposit of 25 USDT belongs to invoice inv-1 now, but its payment is not on record: writing it to the invoice, or noting it on the deposit, failed with an error on this server. The deposit stays with the invoice. This page shows where its payment stands.",
            Pages.Warning(controller));
        // Nothing to decide is left, and the page of the deposit offers to write the payment.
        Assert.Empty((await ListAsync(host)).Deposits);
        var page = await OpenAsync(host, deposit.Id);
        Assert.Equal("inv-1", page.Deposit.InvoiceId);
        Assert.False(page.CanAssign);
        Assert.True(page.CanWritePayment);
    }

    [Fact]
    public async Task A_deposit_the_exchange_took_back_while_it_was_credited_is_not_called_credited()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // Another server process saves that the exchange took the deposit back, right after the deposit
        // became the invoice's and before its payment is written.
        stepped.AfterNextCommitOf(text => text.Contains("\"AssignedManually\"", StringComparison.Ordinal), async () =>
        {
            await using var db = database.CreateContext();
            Assert.Equal(1, await db.Deposits.Where(d => d.Id == deposit.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DepositState.Failed)));
        });
        var controller = Controller(host);

        Pages.Redirect(await ConfirmAsync(controller, host, deposit.Id, "inv-1"), "Deposit");

        Assert.Equal("The exchange rejected or returned the deposit while it was being credited. It belongs to invoice inv-1 now as a payment that does not count. Nothing was credited.",
            Pages.Warning(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
    }

    // ---- Not a payment ----------------------------------------------------------------------------

    [Fact]
    public async Task Setting_a_deposit_aside_moves_it_to_its_own_list_and_putting_it_back_returns_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await StrayAsync(host, account, amount: 3m);
        var controller = Controller(host);

        Pages.Redirect(await controller.SetAside(deposit.Id, true), "Deposits");

        Assert.Equal("The deposit of 3 USDT was set aside. It stays listed under \"Set aside\" and can be put back from there.", Pages.StatusText(controller));
        Assert.Empty((await ListAsync(host)).Deposits);
        var aside = Assert.Single((await ListAsync(host, "aside")).Deposits);
        Assert.Equal(host.Now, aside.SetAsideAt);
        var page = await OpenAsync(host, deposit.Id);
        Assert.NotNull(page.Deposit.SetAsideAt);
        // Still the person's to credit, should it turn out to be a payment after all.
        Assert.True(page.CanAssign);
        Assert.Empty(host.Payments.Added);

        var back = Controller(host);
        Pages.Redirect(await back.SetAside(deposit.Id, false), "Deposits");

        Assert.Equal("The deposit of 3 USDT waits for a decision again.", Pages.StatusText(back));
        Assert.Single((await ListAsync(host)).Deposits);
        Assert.Empty((await ListAsync(host, "aside")).Deposits);
        Assert.Null((await OpenAsync(host, deposit.Id)).Deposit.SetAsideAt);
    }

    // ---- Asking the exchange again ------------------------------------------------------------------

    [Fact]
    public async Task Reading_a_deposit_again_shows_where_it_stands_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account, state: DepositState.Processing);
        Assert.False((await OpenAsync(host, deposit.Id)).CanAssign);
        // Days later the exchange counts it as final. Nobody reads the account by itself.
        host.Advance(TimeSpan.FromDays(4));
        Assert.Equal(0, await host.WatchAsync());
        account.Exchange.Put(host.Deposit("dep-1", 25m, timestamp: deposit.Timestamp));
        var before = Reads(account);
        var controller = Controller(host);

        var redirect = Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(before + 1, Reads(account));
        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(deposit.Timestamp - DepositAttributor.ClockSkew - HistoryRead.Margin, query.From);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(["USDT"], query.Assets!.ToArray());
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal(host.Now, row.LastSeen);
        Assert.Null(row.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.CanAssign);
        Assert.Null(page.Obstacle);

        // Now the person's decision goes through.
        var assign = Controller(host);
        Pages.Redirect(await ConfirmAsync(assign, host, deposit.Id, "inv-1"), "Deposit");
        Assert.Equal("25 USDT was credited to invoice inv-1.", Pages.StatusText(assign));
    }

    [Fact]
    public async Task Reading_again_says_when_the_exchange_no_longer_returns_the_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account, state: DepositState.Pending);
        host.Advance(TimeSpan.FromHours(1));
        account.Exchange.Forget("dep-1");
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("\"Main account\" did not return this deposit, so this read changed nothing about it.", Pages.Warning(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Pending, row.State);
        Assert.Equal(deposit.LastSeen, row.LastSeen);
    }

    [Theory]
    [InlineData(DepositState.Settled)]
    [InlineData(DepositState.Failed)]
    [InlineData(DepositState.Pending)]
    public async Task Reading_again_a_deposit_nothing_changed_about_notes_that_the_exchange_returned_it(DepositState state)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account, state: state);
        // A few minutes later: a read by itself would leave a finished deposit's time as it is.
        host.Advance(TimeSpan.FromMinutes(5));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-10), host.Now, ["USDT"]));
        Assert.Equal(DepositService.IsFinal(state) ? deposit.LastSeen : host.Now, (await host.DepositAsync("dep-1")).LastSeen);
        host.Advance(TimeSpan.FromMinutes(5));
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal((state, host.Now), (row.State, row.LastSeen));
    }

    [Fact]
    public async Task Reading_again_says_when_the_exchange_no_longer_returns_a_finished_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account);
        var other = await StrayAsync(host, account, "dep-2");
        host.Advance(DepositService.LastSeenStep + DepositService.LastSeenStep);
        account.Exchange.Forget("dep-1");
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("\"Main account\" did not return this deposit, so this read changed nothing about it.", Pages.Warning(controller));
        Assert.Equal(deposit.LastSeen, (await host.DepositAsync("dep-1")).LastSeen);
        // The read returned the other one, and acted on it as every read does.
        Assert.Equal(host.Now, (await host.DepositAsync("dep-2")).LastSeen);
        Assert.NotEqual(other.LastSeen, host.Now);
    }

    [Fact]
    public async Task The_page_of_a_finished_deposit_says_how_often_its_last_read_is_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var finished = await StrayAsync(host, account);
        var waiting = await StrayAsync(host, account, "dep-2", state: DepositState.Pending);

        var page = await RenderAsync(host, finished.Id);
        var other = await RenderAsync(host, waiting.Id);

        Assert.Equal("The exchange has finished this deposit. While nothing about it changes, this time is written at most every 60 minutes, however often the account is read.",
            page.TextOf(".deposit-last-read-note"));
        Assert.False(other.Has(".deposit-last-read-note"));
    }

    private static async Task<RenderedView> RenderAsync(TestHost host, string depositId)
    {
        var controller = Controller(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), await controller.Deposit(depositId));
    }

    [Fact]
    public async Task Reading_a_credited_deposit_again_brings_its_payment_up_to_date()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        // The exchange takes longer than BTCPay Server watches the invoice. The server still asks about the
        // deposit, but only every few minutes, and the exchange finishes it right after such a read.
        await StopWatchingAsync(host);
        Assert.Equal(1, await host.WatchAsync());
        account.Exchange.Put(host.Deposit("dep-1", 40m, timestamp: deposit.Timestamp));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);
        Assert.True((await OpenAsync(host, deposit.Id)).CanRead);
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.Equal(RecordedPaymentStatus.Settled, Assert.Single(host.Payments.Updated).Status);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Settled, row.State);
        Assert.Equal("Settled", row.PaymentStatus);
        Assert.Equal("inv-1", row.InvoiceId);
    }

    [Fact]
    public async Task Reading_again_reports_when_the_usual_rules_credit_the_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        await host.ReserveAsync(Store, "inv-tron", networkId: "tron");
        await host.ReserveAsync(Store, "inv-eth", networkId: "ethereum");
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: null));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(AttributionKind.Ambiguous, deposit.Attribution);
        // The exchange now names the network, which settles whose payment it is.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: "tron", timestamp: deposit.Timestamp));
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again, and the usual rules credited it to invoice inv-tron.", Pages.StatusText(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-tron", row.InvoiceId);
        Assert.False(row.AssignedManually);
    }

    [Fact]
    public async Task Reading_again_that_fails_or_takes_too_long_changes_nothing_and_shows_no_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await StrayAsync(host, account, state: DepositState.Pending);
        account.Exchange.FailNextRead(new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.ServiceUnavailable, "-1001",
            $"Internal error; key {account.ApiKey}."));
        var failing = Controller(host);

        var failed = await failing.ReadAgain(deposit.Id);

        Pages.Redirect(failed, "Deposit");
        Assert.StartsWith("\"Main account\" could not be read: ", Pages.StatusText(failing));
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(failing, failed));

        account.Exchange.BeforeRead = (_, token) => Task.Delay(Timeout.Infinite, token);
        var slow = Controller(host);
        slow.ExchangeTimeout = TimeSpan.FromMilliseconds(100);
        Pages.Redirect(await slow.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("\"Main account\" did not answer in time, so nothing about this deposit changed. Try again in a moment.", Pages.Warning(slow));

        var row = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Pending, row.State);
        Assert.Equal(deposit.LastSeen, row.LastSeen);
    }

    // ---- A payment that was never written -----------------------------------------------------------

    /// <summary>A deposit the rules gave to an invoice while BTCPay Server could not be written. The fault is over.</summary>
    private static async Task<DepositData> OwedAsync(TestHost host, TestAccount account, string invoiceId, string id,
        DepositState state = DepositState.Settled)
    {
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        var deposit = await CreditedAsync(host, account, invoiceId, id, state);
        host.Payments.Failure = null;
        Assert.Null(deposit.PaymentId);
        Assert.Empty(host.Payments.Payments);
        return deposit;
    }

    [Fact]
    public async Task A_deposit_whose_payment_was_never_written_says_so_and_offers_to_write_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasOwner);
        Assert.False(page.Deposit.HasPayment);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, deposit.FirstSeen + DepositFollowPolicy.FollowLimit, false, null), page.Deposit.Outlook);
        // The payment is written from what is stored, so the page does not offer to ask the exchange.
        Assert.True(page.CanRead);
        Assert.False(page.OffersRead);
        Assert.False(page.CanAssign);
        var row = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.True(row.PaymentMissing);
        // Looking at the pages writes nothing.
        Assert.Empty(host.Payments.Payments);

        // Once the server no longer tries by itself the page says so, and the button stays.
        host.Time.Now = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;
        var later = await OpenAsync(host, deposit.Id);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, false, DepositLeftAlone.FirstReadTooLongAgo), later.Deposit.Outlook);
        Assert.False(later.Deposit.Outlook.ByItself);
        Assert.True(later.CanWritePayment);
    }

    [Fact]
    public async Task A_deposit_that_has_its_payment_offers_nothing_to_write()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var credited = await CreditedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var stray = await StrayAsync(host, account, "dep-2");
        Assert.Null(stray.InvoiceId);

        foreach (var deposit in new[] { credited, stray })
        {
            var page = await OpenAsync(host, deposit.Id);
            Assert.False(page.Deposit.PaymentMissing);
            Assert.False(page.CanWritePayment);
            Assert.Equal(DepositOutlook.Nothing, page.Deposit.Outlook);
        }
        Assert.True((await OpenAsync(host, credited.Id)).Deposit.HasPayment);
        Assert.False(Assert.Single((await ListAsync(host, "credited")).Deposits).PaymentMissing);

        var paid = Controller(host);
        Pages.Redirect(await paid.WritePayment(credited.Id), "Deposit");
        Assert.Equal("Invoice inv-1 already has the payment of this deposit. Nothing was written again.", Pages.StatusText(paid));
        var ownerless = Controller(host);
        Pages.Redirect(await ownerless.WritePayment(stray.Id), "Deposit");
        Assert.Equal("No invoice owns this deposit, so there is no payment to write.", Pages.StatusText(ownerless));
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
        Assert.Null((await host.DepositAsync("dep-2")).InvoiceId);
    }

    [Fact]
    public async Task Writing_the_payment_from_the_page_writes_it_once_however_often_it_is_pressed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        // Long after the server stopped trying by itself.
        host.Advance(DepositFollowPolicy.FollowLimit + TimeSpan.FromDays(30));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Empty(host.Payments.Payments);
        var reads = Reads(account);
        var controller = Controller(host);

        var redirect = Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal(deposit.Id, redirect.RouteValues!["depositId"]);
        Assert.Equal("The payment of 40 USDT was written to invoice inv-1.", Pages.StatusText(controller));
        var payment = host.Payments.Single();
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal(40m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"), payment.PaymentId);
        // Written from what is stored: no exchange was asked.
        Assert.Equal(reads, Reads(account));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal(payment.PaymentId, row.PaymentId);
        Assert.Equal("inv-1", row.InvoiceId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.False(page.Deposit.PaymentMissing);
        Assert.False(page.CanWritePayment);

        var again = Controller(host);
        Pages.Redirect(await again.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 already has the payment of this deposit. Nothing was written again.", Pages.StatusText(again));
        Assert.Single(host.Payments.Added);
        Assert.Empty(host.Payments.Updated);
    }

    [Fact]
    public async Task Writing_the_payment_of_a_deposit_the_exchange_rejected_credits_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", DepositState.Failed);
        await StopWatchingAsync(host);
        host.Advance(DepositFollowPolicy.FollowLimit);
        Assert.True((await OpenAsync(host, deposit.Id)).CanWritePayment);
        var controller = Controller(host);

        Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal("The deposit was noted on invoice inv-1 as a payment that does not count, because the exchange rejected or returned it. Nothing was credited.",
            Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        Assert.Equal("Unaccounted", (await host.DepositAsync("dep-1")).PaymentStatus);
    }

    [Theory]
    [InlineData(DepositState.Pending)]
    [InlineData(DepositState.Processing)]
    [InlineData(DepositState.Held)]
    public async Task The_payment_of_a_deposit_the_exchange_has_not_finished_is_not_written_from_the_page(DepositState state)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1", state);
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.False(page.CanWritePayment);
        // What the page offers instead: asking the exchange, which writes the payment with what it says now.
        // The server asks by itself too, for as long as it follows the deposit.
        Assert.Equal(new DepositOutlook(DepositNeed.Read, deposit.FirstSeen + DepositFollowPolicy.FollowLimit, false, null), page.Deposit.Outlook);
        Assert.True(page.OffersRead);
        var controller = Controller(host);
        Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Nothing was written: the exchange had not finished this deposit when it was last read, and the payment of such a deposit is never written from what is stored. A read of the account that returns the deposit writes it, with what the exchange says then.",
            Pages.StatusText(controller));
        Assert.Empty(host.Payments.Payments);

        account.Exchange.Put(host.Deposit("dep-1", 40m, timestamp: deposit.Timestamp));
        var read = Controller(host);
        Pages.Redirect(await read.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.False((await OpenAsync(host, deposit.Id)).Deposit.PaymentMissing);
    }

    [Fact]
    public async Task A_payment_that_cannot_be_written_says_why_and_the_deposit_keeps_its_invoice()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);

        host.Payments.UnavailableInvoices.Add("inv-1");
        var gone = Controller(host);
        Pages.Redirect(await gone.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 can't take the payment: it no longer exists, or it can no longer be paid with USDT through ExchangePay. Nothing was written.",
            Pages.StatusText(gone));
        host.Payments.UnavailableInvoices.Clear();

        host.Payments.Failure = new InvalidOperationException($"Connection refused; key {account.ApiKey}.");
        var failing = Controller(host);
        var failed = await failing.WritePayment(deposit.Id);
        Pages.Redirect(failed, "Deposit");
        Assert.Equal("Writing the payment to invoice inv-1 ended in an error on this server, so it is not certain whether the invoice has it. Trying again is safe: a payment that is on the invoice is found, not written a second time. The server's log says what went wrong.",
            Pages.StatusText(failing));
        Assert.DoesNotContain(account.ApiKey, Pages.Everything(failing, failed));
        Assert.DoesNotContain("Connection refused", Pages.Everything(failing, failed));
        host.Payments.Failure = null;

        host.Payments.Seed(new DepositPayment
        {
            InvoiceId = "inv-elsewhere",
            PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
            PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, "dep-1"),
            Asset = "USDT",
            Amount = 40m,
            Status = RecordedPaymentStatus.Settled,
            ReceivedAt = host.Now,
            Details = new BTCPayServer.Plugins.ExchangePay.Payments.ExchangePayPaymentDetails { DepositId = "dep-1" }
        });
        var conflict = Controller(host);
        Pages.Redirect(await conflict.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("BTCPay Server already has a payment for this deposit on another invoice, so nothing was written to invoice inv-1.",
            Pages.StatusText(conflict));

        Assert.Empty(host.Payments.Added);
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.PaymentId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);
    }

    [Fact]
    public async Task Another_store_cannot_have_the_payment_written()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        await host.AddAccountAsync(Other);

        Assert.IsType<NotFoundResult>(await Controller(host, Other).WritePayment(deposit.Id));
        Assert.IsType<NotFoundResult>(await Controller(host).WritePayment("no-such-deposit"));

        Assert.Empty(host.Payments.Payments);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
    }

    // ---- What the pages say about a deposit of an invoice ---------------------------------------------

    [Fact]
    public async Task A_payment_that_is_on_the_invoice_and_could_not_be_noted_is_not_called_unwritten()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        await StopWatchingAsync(host);
        var controller = Controller(host);

        // The plugin's database refuses the note of the payment on the deposit; the invoice takes the payment.
        await using (await database.RefuseUpdatesAsync("Deposits", "NEW.\"PaymentId\" IS NOT NULL"))
            Pages.Redirect(await controller.WritePayment(deposit.Id), "Deposit");

        Assert.Equal("Invoice inv-1 has the payment of this deposit, but that could not be noted on the deposit, so this page still shows no payment. Trying again is safe: the payment is found on the invoice, not written a second time. The server's log says what kept it from being noted.",
            Pages.Warning(controller));
        Assert.Equal("inv-1", Assert.Single(host.Payments.Added).InvoiceId);
        Assert.Null((await host.DepositAsync("dep-1")).PaymentId);
        var page = await OpenAsync(host, deposit.Id);
        Assert.True(page.Deposit.PaymentMissing);
        Assert.True(page.CanWritePayment);

        var again = Controller(host);
        Pages.Redirect(await again.WritePayment(deposit.Id), "Deposit");
        Assert.Equal("Invoice inv-1 had the payment of this deposit already; only the deposit's note of it was missing, and that is written now. The payment itself was not changed.",
            Pages.StatusText(again));
        Assert.Single(host.Payments.Added);
        Assert.False((await OpenAsync(host, deposit.Id)).Deposit.PaymentMissing);
    }

    [Theory]
    [InlineData(DepositState.Settled, RecordedPaymentStatus.Settled, true)]
    [InlineData(DepositState.Failed, RecordedPaymentStatus.Unaccounted, false)]
    [InlineData(DepositState.Processing, RecordedPaymentStatus.Processing, false)]
    [InlineData(DepositState.Held, RecordedPaymentStatus.Processing, false)]
    public async Task A_deposit_is_called_credited_only_when_its_payment_counts(DepositState state, RecordedPaymentStatus status, bool credited)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", state);
        await StopWatchingAsync(host);

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.HasPayment);
        Assert.Equal(status, page.Deposit.PaymentStatus);
        Assert.Equal(credited, page.Deposit.Credited);
        Assert.False(page.Deposit.PaymentOutOfLine);
        var row = Assert.Single((await ListAsync(host, "credited")).Deposits);
        Assert.Equal(credited, row.Credited);
        if (DepositService.IsFinal(state))
        {
            // Nothing about it can change any more, so there is nothing to ask the exchange for.
            Assert.Equal(DepositOutlook.Nothing, page.Deposit.Outlook);
            Assert.False(page.OffersRead);
        }
        else
        {
            Assert.Equal(new DepositOutlook(DepositNeed.Read, deposit.FirstSeen + DepositFollowPolicy.FollowLimit, false, null), page.Deposit.Outlook);
            Assert.True(page.OffersRead);
        }
    }

    [Fact]
    public async Task A_payment_that_could_not_be_brought_up_to_date_is_shown_as_such_and_a_read_on_request_brings_it_in_line()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var deposit = await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        await StopWatchingAsync(host);
        // The exchange takes the deposit back while BTCPay Server cannot be written: the deposit is
        // finished, and the payment on the invoice still waits.
        account.Exchange.Put(host.Deposit("dep-1", 40m, state: DepositState.Failed, timestamp: deposit.Timestamp));
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        var stored = await host.DepositAsync("dep-1");
        Assert.Equal(DepositState.Failed, stored.State);
        Assert.Equal("Processing", stored.PaymentStatus);
        // The fault outlasts the time the server follows the deposit by itself.
        host.Time.Now = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;
        Assert.Equal(0, await host.WatchAsync());

        var page = await OpenAsync(host, deposit.Id);

        Assert.True(page.Deposit.PaymentOutOfLine);
        Assert.False(page.Deposit.Credited);
        Assert.False(page.CanWritePayment);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), page.Deposit.Outlook);
        // The exchange has finished the deposit, and the page still offers the one thing that helps.
        Assert.True(page.OffersRead);

        var failing = Controller(host);
        Pages.Redirect(await failing.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The deposit was read again from \"Main account\", but this server has no record that the payment on invoice inv-1 is what the exchange's answer calls for: bringing the payment up to date, or noting that on the deposit, failed. The server's log says what happened.",
            Pages.Warning(failing));
        Assert.Equal(RecordedPaymentStatus.Processing, host.Payments.Single().Status);

        host.Payments.Failure = null;
        var controller = Controller(host);
        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");
        Assert.Equal("The deposit was read again from \"Main account\".", Pages.StatusText(controller));
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Single().Status);
        var after = await OpenAsync(host, deposit.Id);
        Assert.False(after.Deposit.PaymentOutOfLine);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, after.Deposit.PaymentStatus);
        Assert.Equal(DepositOutlook.Nothing, after.Deposit.Outlook);
        Assert.False(after.OffersRead);
    }

    [Theory]
    [InlineData(DepositState.Processing, false, "The deposit was read again, and the usual rules matched it to invoice inv-tron. Its payment is on the invoice and does not count yet, because the exchange has not finished the deposit.")]
    [InlineData(DepositState.Failed, false, "The deposit was read again, and the usual rules matched it to invoice inv-tron. The exchange rejected or returned the deposit, so its payment does not count. Nothing was credited.")]
    [InlineData(DepositState.Settled, true, "The deposit was read again from \"Main account\". It belongs to invoice inv-tron, but its payment is not on record: writing it failed or was refused, or it was written and could not be noted on the deposit. This page shows where it stands.")]
    public async Task Reading_again_calls_a_deposit_credited_only_when_it_is(DepositState state, bool paymentFails, string message)
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        await host.ReserveAsync(Store, "inv-tron", networkId: "tron");
        await host.ReserveAsync(Store, "inv-eth", networkId: "ethereum");
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: null, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync("dep-1");
        Assert.Equal(AttributionKind.Ambiguous, deposit.Attribution);
        // The exchange now names the network, which settles whose payment it is.
        account.Exchange.Put(host.Deposit("dep-1", 25m, networkId: "tron", state: state, timestamp: deposit.Timestamp));
        if (paymentFails)
            host.Payments.Failure = new InvalidOperationException("The database is not available.");
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal(message, Pages.Warning(controller));
        Assert.Equal("inv-tron", (await host.DepositAsync("dep-1")).InvoiceId);
    }

    [Fact]
    public async Task Reading_again_says_so_when_a_person_credited_the_deposit_in_the_meantime()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // Someone else credits the deposit by hand while this read waits for the exchange.
        account.Exchange.BeforeRead = async (_, _) =>
        {
            account.Exchange.BeforeRead = null;
            Assert.True((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok);
        };
        host.Advance(TimeSpan.FromMinutes(1));
        var controller = Controller(host);

        Pages.Redirect(await controller.ReadAgain(deposit.Id), "Deposit");

        Assert.Equal("The deposit was read again from \"Main account\". In the meantime a person gave it to invoice inv-1.", Pages.StatusText(controller));
    }

    [Fact]
    public async Task Setting_aside_a_deposit_that_got_its_invoice_a_moment_ago_names_that_invoice()
    {
        var stepped = new SteppedDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        var account = await host.AddAccountAsync(Store);
        host.OpenInvoice(Store, "inv-1");
        var deposit = await StrayAsync(host, account);
        // The deposit is credited by hand between this request reading it and setting it aside.
        stepped.BeforeNextStatement(text => text.Contains("\"SetAsideAt\"", StringComparison.Ordinal), async () =>
            Assert.True((await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-1")).Ok));
        var controller = Controller(host);

        Pages.Redirect(await controller.SetAside(deposit.Id, true), "Deposit");

        Assert.Equal("Nothing was changed: the deposit belongs to invoice inv-1.", Pages.StatusText(controller));
        var row = await host.DepositAsync("dep-1");
        Assert.Equal("inv-1", row.InvoiceId);
        Assert.Null(row.SetAsideAt);
    }

    // ---- The lists of deposits that still wait for something -----------------------------------------

    [Fact]
    public async Task The_deposits_that_still_wait_keep_their_own_lists_after_the_server_stopped_working_on_them()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-paid", "dep-paid");
        await StopWatchingAsync(host);
        await StrayAsync(host, account, "dep-open");
        host.Advance(TimeSpan.FromMinutes(10));
        await CreditedAsync(host, account, "inv-unfinished", "dep-unfinished", DepositState.Processing);
        await StopWatchingAsync(host);
        var turned = await CreditedAsync(host, account, "inv-turned", "dep-turned", DepositState.Processing);
        await StopWatchingAsync(host);
        // From here on BTCPay Server takes nothing: no payment is written or brought up to date.
        host.Payments.Failure = new InvalidOperationException("The database is not available.");
        // The exchange takes one deposit back: it is finished, and its payment still waits on the invoice.
        account.Exchange.Put(host.Deposit("dep-turned", 40m, state: DepositState.Failed, timestamp: turned.Timestamp));
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        await CreditedAsync(host, account, "inv-pending", "dep-pending", DepositState.Pending);
        await StopWatchingAsync(host);
        await CreditedAsync(host, account, "inv-unwritten", "dep-unwritten");
        await StopWatchingAsync(host);
        host.Payments.Failure = null;
        Assert.Equal(3, host.Payments.Payments.Count);

        var unwritten = await ListAsync(host, "unwritten");
        var unfinished = await ListAsync(host, " Unfinished");
        var withInvoice = await ListAsync(host, "credited");

        Assert.Equal(DepositLists.Unwritten, unwritten.Show);
        Assert.True(unwritten.SaysWhatTheServerDoes);
        var owed = Assert.Single(unwritten.Deposits);
        Assert.Equal("dep-unwritten", owed.ExchangeDepositId);
        Assert.Equal("inv-unwritten", owed.InvoiceId);
        Assert.True(owed.PaymentMissing);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, owed.FirstSeen + DepositFollowPolicy.FollowLimit, false, null), owed.Outlook);
        Assert.Equal(DepositLists.Unfinished, unfinished.Show);
        Assert.True(unfinished.SaysWhatTheServerDoes);
        var waiting = unfinished.Deposits.ToDictionary(d => d.ExchangeDepositId);
        Assert.Equal(["dep-pending", "dep-turned", "dep-unfinished"], waiting.Keys.Order());
        // No payment on record, and none is written from what is stored while the exchange has not finished it.
        Assert.True(waiting["dep-pending"].PaymentMissing);
        // Finished at the exchange, with a payment that says something else.
        Assert.Equal(DepositState.Failed, waiting["dep-turned"].State);
        Assert.True(waiting["dep-turned"].PaymentOutOfLine);
        Assert.Equal(RecordedPaymentStatus.Processing, waiting["dep-unfinished"].PaymentStatus);
        Assert.False(waiting["dep-unfinished"].PaymentOutOfLine);
        Assert.All(unfinished.Deposits, d =>
            Assert.Equal(new DepositOutlook(DepositNeed.Read, d.FirstSeen + DepositFollowPolicy.FollowLimit, false, null), d.Outlook));
        // Both are parts of the list of deposits with an invoice, and every list's page counts all five.
        Assert.False(withInvoice.SaysWhatTheServerDoes);
        Assert.Equal(["dep-paid", "dep-pending", "dep-turned", "dep-unfinished", "dep-unwritten"], withInvoice.Deposits.Select(d => d.ExchangeDepositId).Order());
        Assert.True(withInvoice.Deposits.Single(d => d.ExchangeDepositId == "dep-paid").Credited);
        foreach (var model in new[] { unwritten, unfinished, withInvoice, await ListAsync(host) })
            Assert.Equal((1, 0, 5, 1, 3), (model.OpenCount, model.AsideCount, model.CreditedCount, model.UnwrittenCount, model.UnfinishedCount));
        Assert.Equal((1, 3, 5), (unwritten.Total, unfinished.Total, withInvoice.Total));

        // Two weeks after the last of them was first read the server does nothing about any of them by
        // itself. They are still listed, each with the reason.
        host.Time.Now = (await host.AllDepositsAsync()).Max(d => d.FirstSeen) + DepositFollowPolicy.FollowLimit;
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(3, host.Payments.Payments.Count);

        unwritten = await ListAsync(host, "unwritten");
        unfinished = await ListAsync(host, "unfinished");

        owed = Assert.Single(unwritten.Deposits);
        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, false, DepositLeftAlone.FirstReadTooLongAgo), owed.Outlook);
        Assert.False(owed.Outlook.ByItself);
        Assert.Equal(3, unfinished.Deposits.Count);
        Assert.All(unfinished.Deposits, d =>
            Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.FirstReadTooLongAgo), d.Outlook));
        Assert.Equal((1, 3), (unwritten.UnwrittenCount, unwritten.UnfinishedCount));

        // What a person does on a deposit's page takes the deposit off its list.
        Pages.Redirect(await Controller(host).WritePayment(owed.Id), "Deposit");
        account.Exchange.Put(host.Deposit("dep-pending", 40m, timestamp: (await host.DepositAsync("dep-pending")).Timestamp));
        account.Exchange.Put(host.Deposit("dep-unfinished", 40m, timestamp: (await host.DepositAsync("dep-unfinished")).Timestamp));
        foreach (var row in unfinished.Deposits)
            Pages.Redirect(await Controller(host).ReadAgain(row.Id), "Deposit");

        var after = await ListAsync(host, "unwritten");
        Assert.Empty(after.Deposits);
        Assert.Empty((await ListAsync(host, "unfinished")).Deposits);
        Assert.Equal((1, 0, 5, 0, 0), (after.OpenCount, after.AsideCount, after.CreditedCount, after.UnwrittenCount, after.UnfinishedCount));
        Assert.Equal(5, host.Payments.Payments.Count);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, host.Payments.Payments.Values.Single(p => p.InvoiceId == "inv-turned").Status);
    }

    [Fact]
    public async Task The_list_says_when_no_key_is_left_to_ask_the_exchange_with()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await CreditedAsync(host, account, "inv-1", "dep-1", DepositState.Processing);
        await StopWatchingAsync(host);
        Assert.NotNull(Assert.Single((await ListAsync(host, "unfinished")).Deposits).Outlook.Until);

        await host.AccountMarks.MarkErrorAsync(account.Id, "The key was refused.", true);

        var row = Assert.Single((await ListAsync(host, "unfinished")).Deposits);
        Assert.Equal(new DepositOutlook(DepositNeed.Read, null, false, DepositLeftAlone.NoWorkingKey), row.Outlook);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
    }

    [Fact]
    public async Task The_list_says_when_only_the_reads_for_an_invoice_still_reach_a_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var deposit = await OwedAsync(host, account, "inv-1", "dep-1");
        // The invoice is still watched when the time for the server's own tries is over.
        host.Time.Now = deposit.FirstSeen + DepositFollowPolicy.FollowLimit;
        await using (var db = database.CreateContext())
            await db.Reservations.ExecuteUpdateAsync(s => s.SetProperty(r => r.LateUntil, host.Now.AddDays(1)));

        var row = Assert.Single((await ListAsync(host, "unwritten")).Deposits);

        Assert.Equal(new DepositOutlook(DepositNeed.Payment, null, true, DepositLeftAlone.FirstReadTooLongAgo), row.Outlook);
        Assert.True(row.Outlook.ByItself);
        // And that read does write the payment.
        host.Advance(DepositFollowPolicy.FollowInterval);
        await host.WatchAsync();
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);
        Assert.Empty((await ListAsync(host, "unwritten")).Deposits);
    }
}
