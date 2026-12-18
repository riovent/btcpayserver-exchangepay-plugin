using System.Security.Claims;
using BTCPayServer.Client;
using BTCPayServer.Components.MainNav;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The page that removes the plugin's data: who may open it, what it tells before anything is removed,
/// what it asks for before it starts, and what it shows while the removal runs, after it and when it
/// stopped half way.
/// </summary>
public sealed class RemovalPageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Address = "/plugins/exchangepay/remove";

    private sealed record Page(
        ExchangePayRemovalController Controller, PluginRemoval Removal, FakeBTCPayRemoval BTCPay, FakePluginUninstall Uninstall, RemovalState State)
    {
        public Task<RenderedView> RenderAsync(IActionResult result) =>
            ViewRenderer.Default.RenderAsync(Controller, nameof(ExchangePayRemovalController.Remove), result);

        public async Task<RenderedView> ShowAsync() => await RenderAsync(await Controller.Remove());

        public Task<IActionResult> SendAsync(string? phrase = PluginRemoval.ConfirmationPhrase, bool anyway = false) =>
            Controller.Remove(new RemovalInput { Phrase = phrase, Anyway = anyway });
    }

    /// <summary>The page over a removal whose side in BTCPay Server is the test's; the plugin's tables are real.</summary>
    private static Page Open(TestDatabase database)
    {
        var state = new RemovalState();
        var btcpay = new FakeBTCPayRemoval();
        var uninstall = new FakePluginUninstall();
        var removal = new PluginRemoval(state, [], btcpay, uninstall, database.Factory, NullLogger<PluginRemoval>.Instance);
        var controller = new ExchangePayRemovalController(removal, new PlainLocalizer());
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Pages.UserId)], "Test"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = http,
            RouteData = new RouteData(),
            ActionDescriptor = new ControllerActionDescriptor()
        };
        controller.TempData = new TempDataDictionary(http, new MemoryTempData());
        return new Page(controller, removal, btcpay, uninstall, state);
    }

    /// <summary>A database of the test's own: a removal that runs to its end drops the plugin's tables.</summary>
    private static async Task<TestDatabase> OwnDatabaseAsync()
    {
        var own = new TestDatabase();
        await own.InitializeAsync();
        return own;
    }

    private static string[] Marks(RenderedView page) => page.TextsOf("#RemovalSteps li .badge").ToArray();

    [Fact]
    public void The_page_is_for_who_may_change_the_server_s_settings_and_goes_on_answering_during_the_removal()
    {
        var type = typeof(ExchangePayRemovalController);
        var authorize = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>());

        Assert.Equal((Policies.CanModifyServerSettings, BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie),
            (authorize.Policy, authorize.AuthenticationSchemes));
        Assert.Single(type.GetCustomAttributes(typeof(AutoValidateAntiforgeryTokenAttribute), inherit: true));
        Assert.Equal("plugins/exchangepay/remove", Assert.Single(type.GetCustomAttributes(typeof(RouteAttribute), inherit: true).Cast<RouteAttribute>()).Template);
        Assert.Empty(type.GetCustomAttributes(typeof(StopsWithRemovalAttribute), inherit: true));
        // No action asks for less, and nothing is removed by following a link.
        var actions = type.GetMethods().Where(method => method.DeclaringType == type && method.IsPublic).ToList();
        Assert.DoesNotContain(actions, action => action.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length > 0
            || action.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Length > 0);
        Assert.Equal(["Again", "Remove"],
            actions.Where(action => action.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).Length > 0
                    && (action.Name == "Again" || action.GetParameters().Length == 1))
                .Select(action => action.Name).Order());
        var get = Assert.Single(actions, action => action.GetCustomAttributes(typeof(HttpGetAttribute), inherit: true).Length > 0);
        Assert.Empty(get.GetParameters());
    }

    [Fact]
    public async Task Before_anything_is_removed_the_page_says_what_goes_what_stays_and_what_is_under_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("store-1");
        await host.AddAccountAsync("store-2");
        var page = Open(database);
        page.BTCPay.Traces = new BTCPayTraces(Stores: 3, StoresWithOwnScript: 1, TemplateNamesPlugin: true, Invoices: 12, OpenInvoices: 2,
            Payments: 7, UnsettledPayments: 1, PayoutsWaiting: 4, PayoutsInProgress: 6, PayoutsCompleted: 9);

        var shown = await page.ShowAsync();

        Assert.Equal("Remove ExchangePay from this server", shown.TextOf("h2"));
        Assert.Contains("2 exchange accounts", shown.TextOf("#RemovesTables"));
        Assert.Contains("0 deposits", shown.TextOf("#RemovesTables"));
        Assert.Contains("settings of 3 stores", shown.TextOf("#RemovesStores"));
        Assert.True(shown.Has("#RemovesTemplate"));
        Assert.Contains("12 invoices", shown.TextOf("#RemovesPrompts"));
        Assert.Contains("4 payouts", shown.TextOf("#RemovesPayouts"));
        Assert.Contains("7 payments", shown.TextOf("#KeepsPayments"));
        Assert.Contains("9 payouts", shown.TextOf("#KeepsPayouts"));
        Assert.Contains("1 stores wrote a rate script", shown.TextOf("#KeepsScripts"));
        Assert.StartsWith("2 open invoices", shown.TextOf("#WayOpenInvoices"));
        Assert.StartsWith("1 payments", shown.TextOf("#WayUnsettled"));
        Assert.StartsWith("4 payouts", shown.TextOf("#WayPayoutsWaiting"));
        Assert.StartsWith("6 payouts", shown.TextOf("#WayPayoutsInProgress"));
        Assert.False(shown.Has("#WayRuns") || shown.Has("#WayWithdrawals") || shown.Has("#WayGiftCards") || shown.Has("#UninstallAlreadyQueued"));
        // The form posts to the page itself, asks for the words and offers to go on anyway.
        Assert.Equal(Address, shown.Attribute("#RemovalForm", "action"));
        Assert.Equal("post", shown.Attribute("#RemovalForm", "method"));
        Assert.Contains(PluginRemoval.ConfirmationPhrase, shown.TextOf("label[for=Phrase]"));
        Assert.True(shown.Has("#Phrase[required]") && shown.Has("#Anyway") && shown.Has("#RemoveEverything"));
        Assert.Null(shown.Attribute("#Anyway", "checked"));
        Assert.False(shown.Has("[data-removal-error]"));
        Assert.Empty(shown.DeadEnds);
        // Looking changes nothing.
        Assert.Equal((RemovalStage.NotStarted, false), (page.Removal.Progress.Stage, page.State.Begun));
        Assert.Empty(page.BTCPay.Taken);
    }

    [Fact]
    public async Task With_nothing_under_way_the_page_asks_for_the_words_only()
    {
        await using var host = await TestHost.CreateAsync(database);
        var page = Open(database);
        page.Uninstall.Queued = true;

        var shown = await page.ShowAsync();

        Assert.False(shown.Has("#RemovalInTheWay") || shown.Has("#Anyway") || shown.Has("#KeepsScripts") || shown.Has("#RemovesTemplate"));
        Assert.True(shown.Has("#Phrase") && shown.Has("#RemoveEverything"));
        Assert.True(shown.Has("#UninstallAlreadyQueued"));
        Assert.Empty(shown.DeadEnds);
    }

    private async Task EnterCardsAsync(params GiftCardRedemptionState[] states)
    {
        await using var db = database.CreateContext();
        var nth = 0;
        foreach (var state in states)
        {
            nth++;
            db.GiftCardRedemptions.Add(new GiftCardRedemptionData
            {
                Id = "card-" + nth, StoreId = "store-1", InvoiceId = "inv-" + nth, AccountId = "account-1", AccountKey = "binance:1",
                CodeHash = "hash-" + nth, CodeHint = "WXYZ", State = state, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
            });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_gift_card_of_which_nobody_knows_what_became_of_it_is_named_among_what_is_under_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        // Two cards whose answer is being looked up, one that waits for a person, and three that are over.
        await EnterCardsAsync(GiftCardRedemptionState.Sending, GiftCardRedemptionState.Unknown, GiftCardRedemptionState.Undecided,
            GiftCardRedemptionState.Redeemed, GiftCardRedemptionState.Refused, GiftCardRedemptionState.NotRedeemed);
        var page = Open(database);

        var shown = await page.ShowAsync();

        // Nothing else is under way: the cards alone bring the warning and the question.
        Assert.Equal(["3 gift cards were entered and it is not known yet whether the exchange redeemed them. That is not looked up any more: "
            + "what a card held may be on the exchange account with nothing written on its invoice."], shown.TextsOf("#RemovalInTheWay li"));
        Assert.Equal("WayGiftCards", shown.Part("#RemovalInTheWay li").Attribute("id"));
        Assert.True(shown.Has("#Anyway"));
        Assert.Empty(shown.DeadEnds);

        // And the form is not taken without the tick.
        var refused = await page.RenderAsync(await page.SendAsync());
        Assert.Equal("Something is still under way. Tick \"Remove anyway\" if it may be cut off. Nothing was removed.",
            refused.TextOf("[data-removal-error]"));
        Assert.StartsWith("3 gift cards", refused.TextOf("#WayGiftCards"));
        Assert.Equal((RemovalStage.NotStarted, false), (page.Removal.Progress.Stage, page.State.Begun));
    }

    [Fact]
    public async Task Gift_cards_that_are_over_are_not_named_among_what_is_under_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        await EnterCardsAsync(GiftCardRedemptionState.Redeemed, GiftCardRedemptionState.Refused, GiftCardRedemptionState.NotRedeemed);
        var page = Open(database);

        var shown = await page.ShowAsync();

        Assert.False(shown.Has("#WayGiftCards") || shown.Has("#RemovalInTheWay") || shown.Has("#Anyway"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("remove exchangepay")]
    [InlineData("REMOVE")]
    [InlineData("REMOVE  EXCHANGEPAY")]
    [InlineData("REMOVE EXCHANGEPAY!")]
    public async Task Without_the_words_typed_as_they_stand_nothing_is_removed(string? phrase)
    {
        await using var host = await TestHost.CreateAsync(database);
        var page = Open(database);

        var result = await page.SendAsync(phrase);

        var shown = await page.RenderAsync(result);
        Assert.Equal($"Type {PluginRemoval.ConfirmationPhrase} to say that you mean it. Nothing was removed.", shown.TextOf("[data-removal-error]"));
        Assert.True(shown.Has("#RemovalForm"));
        Assert.Equal((RemovalStage.NotStarted, false), (page.Removal.Progress.Stage, page.State.Begun));
        Assert.Empty(page.BTCPay.Taken);
    }

    [Fact]
    public async Task What_is_under_way_is_counted_again_when_the_form_arrives_and_needs_its_own_yes()
    {
        await using var own = await OwnDatabaseAsync();
        var page = Open(own);
        var first = await page.ShowAsync();
        Assert.False(first.Has("#Anyway"));
        // An invoice is opened between the page and the form.
        page.BTCPay.Traces = page.BTCPay.Traces with { OpenInvoices = 1 };

        var refused = await page.RenderAsync(await page.SendAsync());

        Assert.Equal("Something is still under way. Tick \"Remove anyway\" if it may be cut off. Nothing was removed.",
            refused.TextOf("[data-removal-error]"));
        Assert.StartsWith("1 open invoices", refused.TextOf("#WayOpenInvoices"));
        Assert.Null(refused.Attribute("#Anyway", "checked"));
        Assert.Equal((RemovalStage.NotStarted, false), (page.Removal.Progress.Stage, page.State.Begun));

        // The tick alone is not the words.
        var ticked = await page.RenderAsync(await page.SendAsync(phrase: "yes", anyway: true));
        Assert.NotNull(ticked.Attribute("#Anyway", "checked"));
        Assert.Single(ticked.TextsOf("[data-removal-error]"));
        Assert.False(page.State.Begun);

        // Blanks around the words are a slip of the hand.
        var started = await page.SendAsync(" " + PluginRemoval.ConfirmationPhrase + " ", anyway: true);

        Pages.Redirect(started, nameof(ExchangePayRemovalController.Remove));
        await page.Removal.Run;
        Assert.Equal(RemovalStage.Done, page.Removal.Progress.Stage);
    }

    [Fact]
    public async Task Once_started_the_page_shows_how_far_the_removal_is_and_does_not_start_it_twice()
    {
        await using var own = await OwnDatabaseAsync();
        var page = Open(own);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.BTCPay.OnStep = async step =>
        {
            if (step != FakeBTCPayRemoval.PayoutsStep)
                return;
            reached.TrySetResult();
            await release.Task;
        };

        Pages.Redirect(await page.SendAsync(), nameof(ExchangePayRemovalController.Remove));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = await page.ShowAsync();
        // The form sent a second time, from another tab, leads to the same page, whatever it carries:
        // nothing is counted again and nobody is told that nothing was removed.
        Pages.Redirect(await page.SendAsync(), nameof(ExchangePayRemovalController.Remove));
        Pages.Redirect(await page.SendAsync("other words"), nameof(ExchangePayRemovalController.Remove));

        Assert.Equal("Removing ExchangePay from this server", running.TextOf("h2"));
        Assert.True(running.Has("#RemovalRunning"));
        Assert.False(running.Has("#RemovalForm") || running.Has("#RemovalDone") || running.Has("#RemovalFailed"));
        // The page asks again by itself while the removal runs.
        Assert.Contains("http-equiv=\"refresh\"", running.Section("PageHeadContent"));
        Assert.Equal(["done", "done", "now", "waiting", "waiting", "waiting"], Marks(running));
        Assert.Equal("2 stores cleaned. The settings new stores start with were cleaned too.", running.TextOf("#StoresCleaned"));
        Assert.False(running.Has("#PayoutsCleaned"));

        release.SetResult();
        await page.Removal.Run;
        var done = await page.ShowAsync();

        Assert.Equal([FakeBTCPayRemoval.StoresStep, FakeBTCPayRemoval.PayoutsStep, FakeBTCPayRemoval.InvoicesStep], page.BTCPay.Taken);
        Assert.True(done.Has("#RemovalDone") && done.Has("#RestartNow"));
        Assert.False(done.Has("#UninstallByHand") || done.Has("#RemovalRunning") || done.Has("#RemovalAgain"));
        Assert.DoesNotContain("refresh", done.Section("PageHeadContent") ?? "");
        Assert.Equal(["done", "done", "done", "done", "done", "done"], Marks(done));
        Assert.Equal("3 payouts cancelled, 1 left in progress.", done.TextOf("#PayoutsCleaned"));
        Assert.Equal("5 unpaid prompts removed. 4 prompts stay, on invoices that were paid through the plugin.", done.TextOf("#InvoicesCleaned"));
        Assert.Empty(running.DeadEnds);
        Assert.Empty(done.DeadEnds);
        // The form of a tab left open arrives when the tables are gone: it counts nothing in them.
        Pages.Redirect(await page.SendAsync(), nameof(ExchangePayRemovalController.Remove));
        Assert.Equal(RemovalStage.Done, page.Removal.Progress.Stage);
    }

    [Fact]
    public async Task A_removal_that_stopped_half_way_can_be_sent_on_from_the_page()
    {
        await using var own = await OwnDatabaseAsync();
        var page = Open(own);
        page.BTCPay.OnStep = step => step == FakeBTCPayRemoval.InvoicesStep
            ? throw new InvalidOperationException("The secret words of an error.")
            : Task.CompletedTask;

        await page.SendAsync();
        await page.Removal.Run;
        var stopped = await page.ShowAsync();

        Assert.True(stopped.Has("#RemovalFailed"));
        // The kind of error, never its words: they may carry what the page's reader must not see.
        Assert.Equal("Unexpected error (InvalidOperationException).", stopped.TextOf("#RemovalError"));
        Assert.DoesNotContain("secret words", stopped.Html);
        Assert.Contains("server's log", stopped.TextOf("#RemovalFailed"));
        Assert.Equal(["done", "done", "done", "stopped here", "waiting", "waiting"], Marks(stopped));
        Assert.Equal(Address + "/again", stopped.Attribute("#RemovalAgain", "action"));
        Assert.Equal("post", stopped.Attribute("#RemovalAgain", "method"));
        Assert.DoesNotContain("refresh", stopped.Section("PageHeadContent") ?? "");
        Assert.Empty(stopped.DeadEnds);
        // The first form, sent again from a tab left open, does not send the removal on: the page that
        // tells where it stopped has its own button for that.
        var takenWhenItStopped = page.BTCPay.Taken.Count;
        Pages.Redirect(await page.SendAsync(), nameof(ExchangePayRemovalController.Remove));
        await page.Removal.Run;
        Assert.Equal(takenWhenItStopped, page.BTCPay.Taken.Count);
        Assert.Equal(RemovalStage.Failed, page.Removal.Progress.Stage);

        page.BTCPay.OnStep = null;
        Pages.Redirect(page.Controller.Again(), nameof(ExchangePayRemovalController.Remove));
        await page.Removal.Run;
        var done = await page.ShowAsync();

        Assert.True(done.Has("#RemovalDone"));
        var taken = page.BTCPay.Taken.Count;
        // Sent once more, when nothing stopped: nothing is taken again.
        Pages.Redirect(page.Controller.Again(), nameof(ExchangePayRemovalController.Remove));
        await page.Removal.Run;
        Assert.Equal(taken, page.BTCPay.Taken.Count);
        Assert.Equal(RemovalStage.Done, page.Removal.Progress.Stage);
    }

    [Fact]
    public async Task When_BTCPay_Server_cannot_be_told_to_uninstall_the_page_says_how_to_do_it_by_hand()
    {
        await using var own = await OwnDatabaseAsync();
        var page = Open(own);
        page.Uninstall.Refuses = new IOException("The list of orders cannot be written.");

        await page.SendAsync();
        await page.Removal.Run;
        var done = await page.ShowAsync();

        Assert.True(done.Has("#RemovalDone") && done.Has("#UninstallByHand"));
        Assert.False(done.Has("#RestartNow"));
        // The last step is not called done: the plugin's files are still there.
        Assert.Equal(["done", "done", "done", "done", "done", "by hand"], Marks(done));
        // The way to BTCPay Server's own page of plugins.
        Assert.False(string.IsNullOrEmpty(done.Attribute("#ToPlugins", "href")));
        Assert.False(string.IsNullOrWhiteSpace(done.TextOf("#UninstallError")));
        Assert.Empty(done.DeadEnds);
    }

    [Fact]
    public async Task The_store_s_menu_stops_leading_to_the_plugin_once_the_removal_began()
    {
        var state = new RemovalState();
        var renderer = new ViewRenderer(services => services.AddSingleton(state));
        var page = Open(database);
        var model = new MainNavViewModel { Store = new StoreData { Id = "store-1" } };
        Task<RenderedView> MenuAsync() => renderer.RenderAsync(page.Controller, nameof(ExchangePayRemovalController.Remove),
            "/Views/Shared/ExchangePay/StoreNav.cshtml", model, partial: true);

        var before = await MenuAsync();
        state.Begin();
        var after = await MenuAsync();

        Assert.Equal("/plugins/store-1/exchangepay", before.Attribute("a", "href"));
        Assert.False(after.Has("a") || after.Has("li"));
    }
}
