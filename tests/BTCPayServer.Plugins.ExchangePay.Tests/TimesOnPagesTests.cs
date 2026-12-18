using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The times on the plugin's pages for a store. Each one is printed the way BTCPay Server prints its own:
/// as an element the browser puts into the reader's zone and words. A page with a list of times carries
/// BTCPay Server's switch between a date and "how long ago" once, because one switch turns every time on
/// the page; a page that only tells about one thing carries none, as BTCPay Server's own pages of that
/// kind do.
/// </summary>
public sealed partial class TimesOnPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-times";
    private const string Switch = ".switch-time-format";

    /// <summary>A date in figures, or an hour and its minutes.</summary>
    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}/\d{1,2}/\d{2,4}\b|\b\d{1,2}:\d{2}\b")]
    private static partial Regex ReadsLikeATime();

    private static UIExchangePayDepositsController Deposits(TestHost host) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            host.Names, new PlainLocalizer()), Store);

    /// <summary>Credits a deposit by hand as a person does: the page first, then the confirmation of what it showed.</summary>
    private static async Task<IActionResult> ConfirmAsync(TestHost host, string depositId, string invoiceId)
    {
        var asked = Pages.Model<AssignDepositViewModel>(await Deposits(host).Assign(depositId, invoiceId));
        return await Deposits(host).Assign(depositId, invoiceId, true, asked.Shown);
    }

    private static UIExchangePayAccountsController Accounts(TestHost host) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), Store);

    private static UIExchangePayOverviewController Overview(TestHost host) =>
        Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck, host.Assets,
            ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), Store);

    private static async Task<RenderedView> ListAsync(TestHost host, string? show = null)
    {
        var controller = Deposits(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposits), await controller.Deposits(show));
    }

    private static async Task<RenderedView> DepositAsync(TestHost host, DepositData deposit)
    {
        var controller = Deposits(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), await controller.Deposit(deposit.Id));
    }

    private static async Task<RenderedView> OverviewAsync(TestHost host)
    {
        var controller = Overview(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), await controller.Overview());
    }

    /// <summary>A deposit on an account no invoice waits on, found by reading the account.</summary>
    private static async Task<DepositData> StrayAsync(TestHost host, TestAccount account, string id)
    {
        account.Exchange.Put(host.Deposit(id, 25m));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        return await host.DepositAsync(id);
    }

    /// <summary>A deposit the rules credited to an invoice that waited on the account.</summary>
    private static async Task<DepositData> CreditedAsync(TestHost host, TestAccount account, string invoiceId, string id, DepositState state)
    {
        await host.ReserveAsync(Store, invoiceId);
        account.Exchange.Put(host.Deposit(id, 40m, state: state));
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        var deposit = await host.DepositAsync(id);
        Assert.Equal(invoiceId, deposit.InvoiceId);
        return deposit;
    }

    /// <summary>
    /// How many times the page prints. Every one of them is the element BTCPay Server prints for a time: it
    /// carries the moment for the browser, the words for "how long ago", and starts as a date. Nothing that
    /// reads like a date or an hour is left on the page outside these elements, also not in a tooltip.
    /// </summary>
    private static int TimesOn(RenderedView page)
    {
        var document = new HtmlParser().ParseDocument(page.Html);
        var times = document.QuerySelectorAll("time");
        foreach (var time in times)
        {
            var moment = time.GetAttribute("datetime");
            Assert.True(DateTimeOffset.TryParseExact(moment, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at),
                $"A time on the page has no moment a browser can read: {time.OuterHtml}");
            Assert.Equal("localized", time.GetAttribute("data-initial"));
            Assert.False(string.IsNullOrWhiteSpace(time.GetAttribute("data-relative")), $"A time can't be switched to \"how long ago\": {time.OuterHtml}");
            Assert.Equal(at.ToString("g", CultureInfo.InvariantCulture), time.TextContent);
        }

        var count = times.Length;
        foreach (var element in document.QuerySelectorAll("time, script, style, template").ToArray())
            element.Remove();
        var rest = document.Body!.TextContent + "\n" + string.Join('\n', document.QuerySelectorAll("[title]").Select(e => e.GetAttribute("title")));
        var plain = ReadsLikeATime().Match(rest);
        Assert.False(plain.Success, $"The page prints a time as plain text: \"{plain.Value}\"");
        return count;
    }

    /// <summary>The page prints this moment as a time.</summary>
    private static void Shows(RenderedView page, DateTimeOffset moment, string within = "") =>
        Assert.True(page.Has($"{within} time[datetime='{moment.ToString("o", CultureInfo.InvariantCulture)}']".Trim()),
            $"The page does not print {moment:o} as a time{(within.Length > 0 ? " in " + within : "")}.");

    [Fact]
    public async Task Every_list_of_deposits_carries_the_switch_once_and_prints_its_times_for_the_browser()
    {
        await using var host = await TestHost.CreateAsync(database);
        // An invoice waits on the first account, then one on the second; nothing waits on the third.
        var first = await host.AddAccountAsync(Store, label: "First account");
        var second = await host.AddAccountAsync(Store, label: "Second account");
        var third = await host.AddAccountAsync(Store, label: "Third account");

        // A list without a row has no time and no switch.
        var empty = await ListAsync(host);
        Assert.Equal(0, TimesOn(empty));
        Assert.Equal(0, empty.Count(Switch));

        var credited = await CreditedAsync(host, first, "inv-credited", "dep-credited", DepositState.Settled);
        var unfinished = await CreditedAsync(host, second, "inv-unfinished", "dep-unfinished", DepositState.Pending);
        var open = await StrayAsync(host, third, "dep-open");
        var aside = await StrayAsync(host, third, "dep-aside");
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, aside.Id, true));
        aside = await host.DepositAsync("dep-aside");
        // Last, because the next read of its account that returns it would write its payment.
        host.OpenInvoice(Store, "inv-unwritten");
        var unwritten = await StrayAsync(host, third, "dep-unwritten");
        host.Payments.Failure = new InvalidOperationException("The database is not reachable.");
        Pages.Redirect(await ConfirmAsync(host, unwritten.Id, "inv-unwritten"), "Deposit");
        host.Payments.Failure = null;

        // The times of each list: one for each row, one more where the row says until when the server goes
        // on by itself or when the deposit was set aside.
        foreach (var (show, deposit, times) in new[]
                 {
                     (DepositLists.Open, open, 1), (DepositLists.Aside, aside, 2), (DepositLists.Credited, credited, 3),
                     (DepositLists.Unwritten, unwritten, 2), (DepositLists.Unfinished, unfinished, 2)
                 })
        {
            var page = await ListAsync(host, show);

            var row = $"#DepositRows tr[data-deposit-id='{deposit.Id}']";
            Assert.True(page.Has(row), $"The list \"{show}\" does not show its deposit.");
            Assert.Equal(times, TimesOn(page));
            Shows(page, deposit.FirstSeen, row + " td.date-col");
            // One switch, in the head of the column of times, where BTCPay Server's own lists have it.
            Assert.Equal(1, page.Count(Switch));
            Assert.Equal(1, page.Count($"#DepositRows thead th.date-col {Switch}"));
            Assert.Equal("First read", page.TextOf("#DepositRows thead th.date-col div > span:first-child"));
        }

        // The list of the deposits set aside has a second column of times, and the one switch turns it too.
        var asidePage = await ListAsync(host, DepositLists.Aside);
        Assert.Equal(2, asidePage.Count("#DepositRows thead th.date-col"));
        Shows(asidePage, aside.SetAsideAt!.Value, $"#DepositRows tr[data-deposit-id='{aside.Id}'] td.date-col");

        // The lists of the deposits that wait say until when the server goes on by itself: as a time.
        Shows(await ListAsync(host, DepositLists.Unfinished), unfinished.FirstSeen + DepositFollowPolicy.FollowLimit);
    }

    [Fact]
    public async Task The_page_of_a_deposit_prints_its_times_for_the_browser_and_carries_the_switch_with_the_list_of_invoices()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.SetStage("inv-1", InvoiceStage.Expired);
        var created = reservation.From.AddMinutes(-1);
        host.Invoices.Set((await host.Invoices.GetAsync("inv-1"))! with { CreatedAt = created });
        // Two days after BTCPay Server stopped watching the invoice the payer sends the money after all.
        host.Time.Now = reservation.LateUntil.AddDays(2);
        account.Exchange.Put(host.Deposit("dep-late", 25m, timestamp: host.Now.AddHours(-3)));
        Pages.Redirect(await Deposits(host).Look(account.Id, "usdt", 1), "Deposits");
        var deposit = await host.DepositAsync("dep-late");
        Assert.Null(deposit.InvoiceId);

        var page = await DepositAsync(host, deposit);

        // The exchange's time, the first and the last read here, and when the invoice asked.
        Assert.Equal(4, TimesOn(page));
        Shows(page, deposit.Timestamp);
        Shows(page, deposit.FirstSeen);
        Shows(page, deposit.LastSeen);
        // The invoices the deposit could belong to are a list of times: it has the switch, once.
        Shows(page, reservation.From, "#DepositCandidates tr[data-invoice-id='inv-1'] td.date-col");
        Assert.Equal(1, page.Count(Switch));
        Assert.Equal(1, page.Count($"#DepositCandidates thead th.date-col {Switch}"));
        Assert.Equal("Asked for USDT", page.TextOf("#DepositCandidates thead th.date-col div > span:first-child"));

        // The page that asks once more before crediting tells about one deposit and one invoice: times, no switch.
        var controller = Deposits(host);
        var asking = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Assign),
            await controller.Assign(deposit.Id, "inv-1"));
        Assert.Equal(2, TimesOn(asking));
        Shows(asking, deposit.Timestamp);
        Shows(asking, created);
        Assert.Equal(0, asking.Count(Switch));

        // Set aside, the deposit says when: one more time on the page, and the switch of the list turns it too.
        Assert.True(await host.DepositDecisions.SetAsideAsync(Store, deposit.Id, true));
        var aside = await host.DepositAsync("dep-late");
        var after = await DepositAsync(host, aside);
        Assert.Equal(5, TimesOn(after));
        Shows(after, aside.SetAsideAt!.Value, "#DepositAside");
        Assert.Equal(1, after.Count(Switch));
    }

    [Fact]
    public async Task The_page_of_a_deposit_that_waits_says_until_when_the_server_goes_on_as_a_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var idle = await host.AddAccountAsync(Store, label: "Second account");
        var unfinished = await CreditedAsync(host, account, "inv-unfinished", "dep-unfinished", DepositState.Pending);
        host.OpenInvoice(Store, "inv-unwritten");
        var unwritten = await StrayAsync(host, idle, "dep-unwritten");
        host.Payments.Failure = new InvalidOperationException("The database is not reachable.");
        Pages.Redirect(await ConfirmAsync(host, unwritten.Id, "inv-unwritten"), "Deposit");
        host.Payments.Failure = null;

        var waiting = await DepositAsync(host, unfinished);
        Assert.Equal(4, TimesOn(waiting));
        Shows(waiting, unfinished.FirstSeen + DepositFollowPolicy.FollowLimit);
        Assert.Equal(0, waiting.Count(Switch));

        var owed = await DepositAsync(host, await host.DepositAsync("dep-unwritten"));
        Assert.Equal(4, TimesOn(owed));
        Shows(owed, unwritten.FirstSeen + DepositFollowPolicy.FollowLimit, "#DepositPaymentTried");
        Assert.Equal(0, owed.Count(Switch));
    }

    [Fact]
    public async Task The_accounts_pages_print_their_times_for_the_browser_and_only_the_list_carries_the_switch()
    {
        await using var host = await TestHost.CreateAsync(database);

        // Without an account there is no list, no time and no switch.
        var none = Accounts(host);
        var nothing = await ViewRenderer.Default.RenderAsync(none, nameof(UIExchangePayAccountsController.Accounts), await none.Accounts());
        Assert.Equal(0, TimesOn(nothing));
        Assert.Equal(0, nothing.Count(Switch));

        var first = await host.AddAccountAsync(Store, "binance", label: "First");
        var second = await host.AddAccountAsync(Store, "okx", label: "Second");
        await host.Reader.ReadAsync(new HistoryRead(first.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        await host.AccountMarks.MarkErrorAsync(second.Id, "The exchange could not be reached.", false);
        var accounts = await host.Accounts.ListAsync(Store);
        var read = Assert.Single(accounts, a => a.Id == first.Id);
        var failed = Assert.Single(accounts, a => a.Id == second.Id);

        var controller = Accounts(host);
        var list = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayAccountsController.Accounts), await controller.Accounts());

        // When the first account was last read, and when the second one's error happened.
        Assert.Equal(2, TimesOn(list));
        Shows(list, read.LastReadAt!.Value, "td.date-col");
        Shows(list, failed.LastErrorAt!.Value);
        Assert.Equal(1, list.Count(Switch));
        Assert.Equal(1, list.Count($"thead th.date-col {Switch}"));
        Assert.Equal("Last read", list.TextOf("thead th.date-col div > span:first-child"));

        // The page of one account tells about that account: times, no switch.
        var editing = Accounts(host);
        var page = await ViewRenderer.Default.RenderAsync(editing, nameof(UIExchangePayAccountsController.EditAccount),
            await editing.EditAccount(second.Id));
        Assert.True(TimesOn(page) >= 2, "The page of an account prints when its error happened and when its assets were last read.");
        Shows(page, failed.LastErrorAt!.Value);
        Assert.Equal(0, page.Count(Switch));
    }

    [Fact]
    public async Task The_overview_carries_the_switch_once_whichever_of_its_lists_is_there()
    {
        await using var host = await TestHost.CreateAsync(database);

        // Nothing set up: no list, no time, no switch.
        var bare = await OverviewAsync(host);
        Assert.Equal(0, TimesOn(bare));
        Assert.Equal(0, bare.Count(Switch));

        // Accounts and nothing that waits: the switch stands in the list of the accounts.
        var account = await host.AddAccountAsync(Store, label: "Main account");
        var other = await host.AddAccountAsync(Store, "okx", label: "Second");
        await host.AccountMarks.MarkErrorAsync(other.Id, "The exchange could not be reached.", false);
        var quiet = await OverviewAsync(host);
        // When each account's assets were last read, and when the second one's error happened.
        Assert.Equal(3, TimesOn(quiet));
        Assert.Equal(1, quiet.Count(Switch));
        Assert.Equal(1, quiet.Count($"#AccountStates thead th.date-col {Switch}"));
        Assert.False(quiet.Has("#UnfinishedRows"));

        // A deposit that waits brings its own list, above the accounts: the switch moves there and stays one.
        var unfinished = await CreditedAsync(host, account, "inv-unfinished", "dep-unfinished", DepositState.Pending);
        var busy = await OverviewAsync(host);
        // Three more: when the deposit was first read, until when the server asks about it, and when its account was last read.
        Assert.Equal(6, TimesOn(busy));
        Shows(busy, unfinished.FirstSeen, $"#UnfinishedRows tr[data-deposit-id='{unfinished.Id}'] td.date-col");
        Shows(busy, unfinished.FirstSeen + DepositFollowPolicy.FollowLimit, "#UnfinishedRows");
        Assert.Equal(1, busy.Count(Switch));
        Assert.Equal(1, busy.Count($"#UnfinishedRows thead th.date-col {Switch}"));
    }
}
