using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Xunit.Sdk;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The support that renders the plugin's views for the tests: that it finds every view compiled into the
/// plugin, that what comes out is what BTCPay Server's own pieces make of a view, and that it says in plain
/// words what is missing when a view can't be rendered.
/// </summary>
public sealed class ViewRenderingTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-views";

    private static UIExchangePayOverviewController Overview(TestHost host, StoreData? store = null) =>
        Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck, host.Assets,
            ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), Store, store);

    private static Task<RenderedView> RenderAsync(Controller controller, string view, object? model, bool partial = false) =>
        ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), view, model, partial);

    [Fact]
    public void Every_view_compiled_into_the_plugin_is_there_to_be_rendered()
    {
        Assert.Contains("/Views/ExchangePay/Overview.cshtml", ViewRenderer.PluginViews);
        Assert.Contains("/Views/ExchangePay/_Nav.cshtml", ViewRenderer.PluginViews);

        // The view start and the view imports are compiled in like every other view.
        Assert.Contains("/Views/ExchangePay/_ViewStart.cshtml", ViewRenderer.PluginViews);
        Assert.All(ViewRenderer.PluginViews, view => Assert.True(ViewRenderer.Default.Finds(view), view));
    }

    [Fact]
    public async Task A_page_comes_out_with_its_title_its_body_and_BTCPay_Server_s_own_pieces()
    {
        await using var host = await TestHost.CreateAsync(database);
        var store = new StoreData { Id = Store, StoreName = "Test store" };
        Assert.True(StoreAssets.SetAccepted(store, "USDT", true));
        var controller = Overview(host, store);

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), await controller.Overview());

        // The view start of the plugin ran and asked for BTCPay Server's layout; the title is the one the view set.
        Assert.Equal("_Layout", page.Layout);
        Assert.Equal("ExchangePay overview", page.Title);
        Assert.Equal("ExchangePay overview", page.TextOf("h2"));
        // The plugin's own partial, with links made from the routes of the plugin's controllers.
        Assert.Equal(["Overview", "Accounts", "Assets", "Names", "Deposits", "Gift cards", "Settlement", "Settings"], page.TextsOf("#SectionNav a"));
        Assert.Equal($"/plugins/{Store}/exchangepay", page.Attribute("#SectionNav a.active", "href"));
        Assert.Equal($"/plugins/{Store}/exchangepay/accounts", page.Part("#SectionNav").Parts("a")[1].Attribute("href"));
        Assert.Empty(page.DeadEnds);
        // A form that posts carries the anti-forgery token BTCPay Server asks every such request for.
        Assert.Equal($"/plugins/{Store}/exchangepay/rates", page.Attribute("#CheckRatesForm", "action"));
        Assert.Equal("post", page.Attribute("#CheckRatesForm", "method"));
        Assert.Equal(1, page.Part("#CheckRatesForm").Count("input[type=hidden][name=__RequestVerificationToken]"));
        // What is in the markup and not for the eye is not part of the text.
        Assert.DoesNotContain("__RequestVerificationToken", page.Text);
        Assert.Contains("ExchangePay overview", page.Text);
    }

    [Fact]
    public async Task The_status_message_of_the_request_is_printed_by_BTCPay_Server_s_partial()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Overview(host);
        controller.TempData[BTCPayServer.Abstractions.Constants.WellKnownTempData.SuccessMessage] = "Saved <b>twice</b>.";

        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), await controller.Overview());

        // As text, not as markup.
        Assert.Equal("Saved <b>twice</b>.", page.TextOf(".alert-success"));
        Assert.False(page.Has(".alert-success b"));
    }

    [Fact]
    public async Task A_partial_is_rendered_alone()
    {
        await using var host = await TestHost.CreateAsync(database);

        var nav = await RenderAsync(Overview(host), "/Views/ExchangePay/_Nav.cshtml", "Deposits", partial: true);

        Assert.Null(nav.Layout);
        Assert.Equal("Deposits", nav.TextOf("a.active"));
        Assert.Equal($"/plugins/{Store}/exchangepay/deposits", nav.Attribute("a.active", "href"));
    }

    [Fact]
    public async Task A_permission_a_view_asks_for_is_granted_unless_the_test_refuses_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var model = new BTCPayServer.Components.MainNav.MainNavViewModel { Store = new StoreData { Id = Store } };

        var granted = await RenderAsync(Overview(host), "/Views/Shared/ExchangePay/StoreNav.cshtml", model, partial: true);
        var refusing = Overview(host);
        ViewRenderer.Refuse(refusing.HttpContext, Policies.CanModifyStoreSettings);
        var refused = await RenderAsync(refusing, "/Views/Shared/ExchangePay/StoreNav.cshtml", model, partial: true);

        Assert.Equal($"/plugins/{Store}/exchangepay", granted.Attribute("a", "href"));
        Assert.False(refused.Has("a"));
    }

    [Fact]
    public async Task A_renderer_of_its_own_takes_the_services_a_test_hands_in()
    {
        await using var host = await TestHost.CreateAsync(database);
        using var renderer = new ViewRenderer(services =>
            services.Replace(ServiceDescriptor.Singleton<IStringLocalizerFactory>(new MarkingLocalizerFactory())));

        var nav = await renderer.RenderAsync(Overview(host), nameof(UIExchangePayOverviewController.Overview), "/Views/ExchangePay/_Nav.cshtml", "Assets", partial: true);

        // Every text of the partial went through the localizer BTCPay Server's tag helper asks for.
        Assert.Equal(["[Overview]", "[Accounts]", "[Assets]", "[Names]", "[Deposits]", "[Gift cards]", "[Settlement]", "[Settings]"], nav.TextsOf("a"));
    }

    [Fact]
    public async Task What_a_view_needs_and_does_not_get_is_named()
    {
        await using var host = await TestHost.CreateAsync(database);
        var controller = Overview(host);

        // A view that injects services the support does not bring: two of BTCPay Server and the store's names.
        var missing = await Assert.ThrowsAsync<XunitException>(() =>
            RenderAsync(controller, "/Views/Shared/ExchangePay/ViewExchangePayPaymentData.cshtml", null, partial: true));
        Assert.Contains("/Views/Shared/ExchangePay/ViewExchangePayPaymentData.cshtml could not be rendered", missing.Message);
        Assert.Matches(@"needs the service BTCPayServer\.(Services\.DisplayFormatter|Payments\.PaymentMethodHandlerDictionary|Plugins\.ExchangePay\.Services\.StoreNames)", missing.Message);
        Assert.Contains("new ViewRenderer(services =>", missing.Message);

        // A model of another kind than the view's.
        var wrongModel = await Assert.ThrowsAsync<XunitException>(() =>
            RenderAsync(controller, "/Views/ExchangePay/Overview.cshtml", new AssetsViewModel { StoreId = Store }));
        Assert.Contains("/Views/ExchangePay/Overview.cshtml could not be rendered", wrongModel.Message);
        Assert.Contains(nameof(AssetsViewModel), wrongModel.Message);
        Assert.Contains(nameof(OverviewViewModel), wrongModel.Message);

        // A view that does not exist, with the ones that do.
        var unknown = await Assert.ThrowsAsync<XunitException>(() => RenderAsync(controller, "/Views/ExchangePay/Nothing.cshtml", null));
        Assert.Contains("\"/Views/ExchangePay/Nothing.cshtml\" was not found", unknown.Message);
        Assert.Contains("/Views/ExchangePay/Overview.cshtml", unknown.Message);

        // An action the controller does not have.
        var noAction = await Assert.ThrowsAsync<XunitException>(() =>
            ViewRenderer.Default.RenderAsync(controller, "Nothing", "/Views/ExchangePay/Overview.cshtml", null));
        Assert.Contains("has no action Nothing", noAction.Message);
        Assert.Contains(nameof(UIExchangePayOverviewController.CheckRates), noAction.Message);
    }

    /// <summary>A localizer that puts every text in brackets, so a text that went through it can be told from one that did not.</summary>
    private sealed class MarkingLocalizerFactory : IStringLocalizerFactory
    {
        public IStringLocalizer Create(Type resourceSource) => new Marking();
        public IStringLocalizer Create(string baseName, string location) => new Marking();

        private sealed class Marking : IStringLocalizer
        {
            public LocalizedString this[string name] => new(name, "[" + name + "]");
            public LocalizedString this[string name, params object[] arguments] => new(name, "[" + string.Format(name, arguments) + "]");
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
        }
    }
}
