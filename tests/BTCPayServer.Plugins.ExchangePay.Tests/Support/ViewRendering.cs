using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Abstractions.Services;
using BTCPayServer.Data;
using BTCPayServer.Hosting;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Security;
using BTCPayServer.Services;
using Ganss.Xss;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Localization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Sdk;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// Renders the plugin's Razor views the way BTCPay Server does, without a server: the views are the ones
/// compiled into the plugin, they run with BTCPay Server's own tag helpers, view imports, view components,
/// partials and localizer, and their links are made from the routes of the plugin's and BTCPay Server's
/// controllers.
/// <para>
/// What is not BTCPay Server's: its layout. It needs the signed-in user, the store list and the database,
/// so a bare one stands in for it. The bare layout prints the title, the body and every section the view
/// defines, so the scripts a view hands to the layout are there to be looked at; the menu, the header and
/// the style sheets and scripts of BTCPay Server's own layout are not. Nothing runs the scripts.
/// </para>
/// <para>
/// A permission asked for by a tag helper is granted unless the test refuses it, a file under the web root
/// does not exist (so no version is added to its address), and the translations are the ones BTCPay Server
/// starts with: none is loaded from a database.
/// </para>
/// </summary>
internal sealed partial class ViewRenderer : IDisposable
{
    private static readonly Lazy<ViewRenderer> Shared = new(() => new ViewRenderer());

    private readonly ServiceProvider _services;
    private readonly EndpointDataSource _endpoints;

    /// <summary>The renderer every test can share. It holds nothing of a test.</summary>
    public static ViewRenderer Default => Shared.Value;

    /// <param name="configure">
    /// Registers what a view asks for and the renderer does not bring, for example a service the view
    /// injects.
    /// </param>
    public ViewRenderer(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        var environment = new RenderEnvironment();
        // MVC reads the environment out of the collection to find the application's own views and controllers.
        services.AddSingleton<IWebHostEnvironment>(environment);
        services.AddSingleton<IHostEnvironment>(environment);
        var diagnostics = new DiagnosticListener("Microsoft.AspNetCore");
        services.AddSingleton(diagnostics);
        services.AddSingleton<DiagnosticSource>(diagnostics);
        services.AddLogging();
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        // The keys of the anti-forgery tokens. They live as long as the renderer.
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

        // The routes, as BTCPay Server's startup sets them up.
        ValidateControllerNameTransformer.Register(services);
        LowercaseTransformer.Register(services);

        services.AddMvc()
            .AddRazorOptions(options =>
            {
                // BTCPay Server's own additions: view components and plugin areas.
                options.ViewLocationFormats.Add("/{0}.cshtml");
                options.PageViewLocationFormats.Add("/{0}.cshtml");
                options.AreaViewLocationFormats.Add("/{0}.cshtml");
                options.AreaViewLocationFormats.Add("/Plugins/{2}/Views/{1}/{0}.cshtml");
                options.AreaViewLocationFormats.Add("/Plugins/{2}/Views/{0}.cshtml");
                options.AreaViewLocationFormats.Add("/Plugins/{2}/Views/Shared/{0}.cshtml");
            })
            .AddNewtonsoftJson()
            // BTCPay Server adds a plugin's assembly the same way when it loads the plugin.
            .AddApplicationPart(typeof(ExchangePayPlugin).Assembly);

        AddBTCPayViewServices(services);
        services.Replace(ServiceDescriptor.Singleton<IAuthorizationService, Visitor>());
        configure?.Invoke(services);
        // The plugin's link in a store's menu asks whether the plugin is being removed. A test that
        // renders it during a removal hands its own state in above.
        services.TryAddSingleton<RemovalState>();

        _services = services.BuildServiceProvider();

        var app = new ApplicationBuilder(_services);
        app.UseRouting();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            endpoints.MapControllerRoute("default", "{controller:validate=UIHome}/{action:lowercase=Index}/{id?}");
        });
        _endpoints = _services.GetRequiredService<EndpointDataSource>();
    }

    /// <summary>
    /// What BTCPay Server's views, partials, view components and tag helpers ask for, registered as BTCPay
    /// Server registers it. Two pieces are not public there and are taken by name; when BTCPay Server
    /// renames them, the message says which.
    /// </summary>
    private static void AddBTCPayViewServices(IServiceCollection services)
    {
        var btcpay = typeof(Startup).Assembly;
        Type Internal(string name) => btcpay.GetType(name)
            ?? throw new XunitException($"The view rendering support expects the type {name} in BTCPay Server. It is not there any more: look how BTCPay Server registers it now and follow that.");
        HtmlSanitizer Sanitizer(string method) =>
            Internal("BTCPayServer.Hosting.HtmlSanitizerFactory")
                .GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes)?.Invoke(null, null) as HtmlSanitizer
            ?? throw new XunitException($"The view rendering support expects BTCPayServer.Hosting.HtmlSanitizerFactory.{method}() in BTCPay Server. It is not there any more: look how BTCPay Server makes its sanitizer now and follow that.");

        services.AddTransient<Safe>();
        services.AddSingleton(Sanitizer("Create"));
        services.AddSingleton(new RichTextHtmlSanitizer(Sanitizer("CreateRichText")));
        services.Replace(ServiceDescriptor.Singleton(typeof(IJsonHelper), Internal("BTCPayServer.Services.StrictJsonHelper")));
        services.AddScoped<ContentSecurityPolicies>();

        // The localizer: BTCPay Server's own, with the translations it has before any is loaded.
        services.AddSingleton(new Logs());
        services.AddSingleton(new ApplicationDbContextFactory(
            Options.Create(new DatabaseOptions { ConnectionString = "Host=view-rendering-uses-no-database.invalid" }), NullLoggerFactory.Instance));
        services.AddSingleton<ISettingsAccessor<PoliciesSettings>>(new Policies());
        services.AddSingleton<LocalizerService>();
        services.AddSingleton<TranslationsAccessor>();
        services.AddSingleton<IStringLocalizerFactory, LocalizerFactory>();
        services.AddSingleton<IHtmlLocalizerFactory, LocalizerFactory>();
        services.AddSingleton<ViewLocalizer>();
        services.AddSingleton(provider => provider.GetRequiredService<IStringLocalizerFactory>().Create("", ""));
        services.AddLocalization();
    }

    /// <summary>The views compiled into the plugin, by their paths.</summary>
    public static IReadOnlyList<string> PluginViews { get; } = typeof(ExchangePayPlugin).Assembly
        .GetCustomAttributes(typeof(Microsoft.AspNetCore.Razor.Hosting.RazorCompiledItemAttribute), false)
        .Cast<Microsoft.AspNetCore.Razor.Hosting.RazorCompiledItemAttribute>()
        .Select(item => item.Identifier)
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToArray();

    /// <summary>True when the view engine has a view at this path.</summary>
    public bool Finds(string view)
    {
        using var scope = _services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IRazorViewEngine>().GetView(executingFilePath: null, view, isMainPage: false).Success;
    }

    /// <summary>Renders what an action of the controller returned: its view with its model.</summary>
    /// <param name="action">The method of the controller that was called. The page's own links start from its address.</param>
    public Task<RenderedView> RenderAsync(Controller controller, string action, IActionResult result) => result switch
    {
        ViewResult view => RenderAsync(controller, action, view.ViewName ?? action, view.Model, partial: false, view.ViewData),
        PartialViewResult partial => RenderAsync(controller, action, partial.ViewName ?? action, partial.Model, partial: true, partial.ViewData),
        _ => throw new XunitException($"Only a view can be rendered, and {controller.GetType().Name}.{action} returned {result.GetType().Name}.")
    };

    /// <summary>
    /// Renders one view with a model, as if the action of the controller had returned it. The request, the
    /// posted values with their errors and the status message are the controller's.
    /// </summary>
    /// <param name="view">The path of the view, like <c>/Views/ExchangePay/Overview.cshtml</c>, or its name.</param>
    /// <param name="partial">True renders the view alone: no view start runs and no layout is asked for.</param>
    /// <param name="viewData">What the action left for the view beside the model.</param>
    public Task<RenderedView> RenderAsync(Controller controller, string action, string view, object? model,
        bool partial = false, ViewDataDictionary? viewData = null)
    {
        var http = controller.ControllerContext.HttpContext
            ?? throw new XunitException("The controller has no request. Pages.Arm gives it one.");
        return RenderAsync(http, controller.GetType(), action, controller.ModelState, controller.TempData, viewData ?? controller.ViewData, view, model, partial);
    }

    /// <summary>
    /// Renders a partial of the plugin the way one of BTCPay Server's own pages does at a place where
    /// plugins add to it: the request is at that page's action, so the partial's links start from there.
    /// </summary>
    /// <param name="controller">The controller of BTCPay Server's page. It is not made: only its routes are used.</param>
    /// <param name="activePage">The line of the menu that BTCPay Server's page asked to have marked, if it asked for one.</param>
    public Task<RenderedView> RenderOnAsync(HttpContext http, Type controller, string action, string view, object? model, string? activePage = null)
    {
        var data = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary());
        if (activePage is not null)
            data["ActivePage"] = activePage;
        return RenderAsync(http, controller, action, new ModelStateDictionary(), new TempDataDictionary(http, new MemoryTempData()), data, view, model, partial: true);
    }

    /// <summary>
    /// Hands over what makes the addresses on a page of this action: the routes are the plugin's and
    /// BTCPay Server's, and the request is where routing would have left it.
    /// </summary>
    public async Task<T> WithUrlsAsync<T>(HttpContext http, Type controller, string action, Func<IUrlHelper, Task<T>> use)
    {
        using var scope = _services.CreateScope();
        var before = http.RequestServices;
        http.RequestServices = scope.ServiceProvider;
        try
        {
            var context = At(http, controller, action, new ModelStateDictionary());
            return await use(scope.ServiceProvider.GetRequiredService<IUrlHelperFactory>().GetUrlHelper(context));
        }
        finally
        {
            http.RequestServices = before;
        }
    }

    /// <summary>Puts the request where routing would have left it: at the action, with the values of its route.</summary>
    private ActionContext At(HttpContext http, Type controller, string action, ModelStateDictionary modelState)
    {
        var endpoint = EndpointOf(controller, action);
        var descriptor = endpoint.Metadata.GetRequiredMetadata<ControllerActionDescriptor>();
        http.SetEndpoint(endpoint);
        foreach (var (key, value) in descriptor.RouteValues)
        {
            if (!string.IsNullOrEmpty(value))
                http.Request.RouteValues[key] = value;
        }
        return new ActionContext(http, new RouteData(http.Request.RouteValues), descriptor, modelState);
    }

    private async Task<RenderedView> RenderAsync(HttpContext http, Type controller, string action, ModelStateDictionary modelState,
        ITempDataDictionary tempData, ViewDataDictionary? viewData, string view, object? model, bool partial)
    {
        using var scope = _services.CreateScope();
        var provider = scope.ServiceProvider;
        var before = http.RequestServices;
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        http.RequestServices = provider;
        accessor.HttpContext = http;
        try
        {
            var context = At(http, controller, action, modelState);

            var engine = provider.GetRequiredService<IRazorViewEngine>();
            var found = engine.GetView(executingFilePath: null, view, isMainPage: !partial);
            if (!found.Success)
                found = engine.FindView(context, view, isMainPage: !partial);
            if (!found.Success || found.View is not RazorView compiled)
            {
                throw new XunitException(
                    $"The view \"{view}\" was not found. It was looked for at:\n  " +
                    string.Join("\n  ", found.SearchedLocations ?? []) +
                    "\nThe views compiled into the plugin are:\n  " + string.Join("\n  ", PluginViews));
            }

            // The same pages MVC would run, with the layout looked up through the bare one.
            var rendering = new RazorView(new BareLayoutEngine(engine), provider.GetRequiredService<IRazorPageActivator>(),
                compiled.ViewStartPages, compiled.RazorPage, provider.GetRequiredService<HtmlEncoder>(),
                provider.GetRequiredService<DiagnosticListener>());

            // The view data as MVC makes it for a controller: with the metadata of the model's properties.
            var data = new ViewDataDictionary(provider.GetRequiredService<IModelMetadataProvider>(), modelState);
            foreach (var (key, value) in viewData?.ToArray() ?? [])
                data[key] = value;
            data.Model = model;

            await using var writer = new StringWriter();
            var viewContext = new ViewContext(context, rendering, data, tempData, writer,
                provider.GetRequiredService<IOptions<MvcViewOptions>>().Value.HtmlHelperOptions);
            try
            {
                await rendering.RenderAsync(viewContext);
            }
            catch (Exception ex) when (ex is not XunitException)
            {
                throw Explain(compiled.Path, ex);
            }
            return new RenderedView(writer.ToString());
        }
        finally
        {
            accessor.HttpContext = null;
            http.RequestServices = before;
        }
    }

    /// <summary>Refuses a permission to whoever looks at the pages of this request. Every other one stays granted.</summary>
    public static void Refuse(HttpContext http, params string[] policies)
    {
        var refused = http.Items[typeof(Visitor)] as HashSet<string> ?? new HashSet<string>(StringComparer.Ordinal);
        refused.UnionWith(policies);
        http.Items[typeof(Visitor)] = refused;
    }

    private RouteEndpoint EndpointOf(Type controller, string action)
    {
        var actions = _endpoints.Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => (Endpoint: endpoint, Action: endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Where(e => e.Action is not null && e.Action.ControllerTypeInfo.AsType() == controller)
            .ToArray();
        var match = actions.FirstOrDefault(e => e.Action!.MethodInfo.Name == action).Endpoint;
        return match ?? throw new XunitException(actions.Length == 0
            ? $"{controller.Name} has no action with a route. The rendering support knows the controllers of the plugin and of BTCPay Server."
            : $"{controller.Name} has no action {action}. It has: {string.Join(", ", actions.Select(e => e.Action!.MethodInfo.Name).Distinct())}.");
    }

    /// <summary>Says what a view could not be rendered for, in words a test's output is read by.</summary>
    private static XunitException Explain(string view, Exception error)
    {
        var missing = MissingService().Match(error.Message);
        if (error is InvalidOperationException && missing.Success)
        {
            var service = missing.Groups[1].Success ? missing.Groups[1].Value : missing.Groups[2].Value;
            var user = missing.Groups[3].Success ? $" (asked for by {missing.Groups[3].Value})" : "";
            return new XunitException(
                $"The view {view} could not be rendered: it needs the service {service}{user}, and the view rendering support does not bring it. " +
                "Hand it in: new ViewRenderer(services => services.AddSingleton(...)).", error);
        }
        return new XunitException($"The view {view} could not be rendered: {error.GetType().Name}: {error.Message}", error);
    }

    [GeneratedRegex(@"No service for type '([^']+)' has been registered|Unable to resolve service for type '([^']+)' while attempting to activate '([^']+)'")]
    private static partial Regex MissingService();

    public void Dispose() => _services.Dispose();

    private sealed class RenderEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = typeof(Startup).Assembly.GetName().Name!;
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>The server's policies as they are before anybody changed one. Only loading translations reads them.</summary>
    private sealed class Policies : ISettingsAccessor<PoliciesSettings>
    {
        public PoliciesSettings Settings { get; } = new();
    }

    /// <summary>Whoever looks at the page may do everything, except what a test refused with <see cref="Refuse"/>.</summary>
    private sealed class Visitor(IHttpContextAccessor accessor) : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Success());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(accessor.HttpContext?.Items[typeof(Visitor)] is HashSet<string> refused && refused.Contains(policyName)
                ? AuthorizationResult.Failed()
                : AuthorizationResult.Success());
    }

    /// <summary>
    /// The view engine for everything except a layout that is not the plugin's own: BTCPay Server's layouts
    /// can't be rendered here, and the bare one stands in for whichever the view asked for.
    /// </summary>
    private sealed class BareLayoutEngine(IRazorViewEngine engine) : IRazorViewEngine
    {
        public RazorPageResult GetPage(string executingFilePath, string pagePath)
        {
            var result = engine.GetPage(executingFilePath, pagePath);
            return result.Page is null ? result : Bare(result, pagePath);
        }

        public RazorPageResult FindPage(ActionContext context, string pageName)
        {
            var result = engine.FindPage(context, pageName);
            return result.Page is null ? result : Bare(result, pageName);
        }

        private static RazorPageResult Bare(RazorPageResult found, string asked) =>
            found.Page.GetType().Assembly == typeof(ExchangePayPlugin).Assembly
                ? found
                : new RazorPageResult(found.Name, new BareLayout(asked) { Path = found.Page.Path });

        public string? GetAbsolutePath(string? executingFilePath, string? pagePath) => engine.GetAbsolutePath(executingFilePath, pagePath);
        public ViewEngineResult FindView(ActionContext context, string viewName, bool isMainPage) => engine.FindView(context, viewName, isMainPage);
        public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage) => engine.GetView(executingFilePath, viewPath, isMainPage);
    }

    /// <summary>A page with the title, the body and every section of the view, and nothing else.</summary>
    private sealed class BareLayout(string asked) : RazorPage<dynamic>
    {
        public override async Task ExecuteAsync()
        {
            WriteLiteral("<!DOCTYPE html>\n<html data-layout=\"");
            Write(asked);
            // The line of BTCPay Server's menu the view asked to have marked.
            WriteLiteral("\" data-active-page=\"");
            Write(ViewData["ActivePage"]?.ToString());
            WriteLiteral("\">\n<head><title>");
            Write(ViewData["Title"]?.ToString());
            WriteLiteral("</title></head>\n<body>\n<main>");
            Write(RenderBody());
            WriteLiteral("</main>\n");
            foreach (var section in PreviousSectionWriters.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray())
            {
                WriteLiteral("<section data-section=\"");
                Write(section);
                WriteLiteral("\">");
                Write(await RenderSectionAsync(section));
                WriteLiteral("</section>\n");
            }
            WriteLiteral("</body>\n</html>\n");
        }
    }
}

/// <summary>
/// What a view printed, to be asked about with CSS selectors. Texts come back the way a reader sees them:
/// on one line, with one space wherever the markup has several or a line break.
/// </summary>
internal sealed partial class RenderedView
{
    private readonly IElement _root;

    public RenderedView(string html)
    {
        Html = html;
        _root = new HtmlParser().ParseDocument(html).DocumentElement;
    }

    private RenderedView(string html, IElement root)
    {
        Html = html;
        _root = root;
    }

    /// <summary>The markup as it was written, of the whole view also when this is a part of it.</summary>
    public string Html { get; }

    /// <summary>The layout the view asked for, null when it asked for none (a partial).</summary>
    public string? Layout => _root.Owner?.DocumentElement.GetAttribute("data-layout");

    /// <summary>The line of BTCPay Server's menu the view asked its layout to mark. Null for a view that was rendered alone.</summary>
    public string? ActivePage => _root.Owner?.DocumentElement.GetAttribute("data-active-page");

    public string Title => _root.Owner?.Title ?? "";

    /// <summary>Everything a reader sees in this part. Scripts, styles and templates are left out.</summary>
    public string Text => Read(_root);

    public bool Has(string selector) => _root.QuerySelector(selector) is not null;

    public int Count(string selector) => _root.QuerySelectorAll(selector).Length;

    /// <summary>The one element the selector finds, as a part to ask further.</summary>
    public RenderedView Part(string selector) => new(Html, One(selector));

    /// <summary>The parts the selector finds, in the order of the page.</summary>
    public IReadOnlyList<RenderedView> Parts(string selector) =>
        _root.QuerySelectorAll(selector).Select(element => new RenderedView(Html, element)).ToArray();

    /// <summary>The text of the one element the selector finds.</summary>
    public string TextOf(string selector) => Read(One(selector));

    public IReadOnlyList<string> TextsOf(string selector) => _root.QuerySelectorAll(selector).Select(Read).ToArray();

    /// <summary>An attribute of this part itself. Null when it is not there.</summary>
    public string? Attribute(string name) => _root.GetAttribute(name);

    /// <summary>An attribute of the one element the selector finds. Null when the attribute is not there.</summary>
    public string? Attribute(string selector, string name) => One(selector).GetAttribute(name);

    /// <summary>What the view handed to the layout under this name, as markup. Null when the view has no such section.</summary>
    public string? Section(string name) =>
        _root.Owner?.QuerySelectorAll("section[data-section]").FirstOrDefault(s => s.GetAttribute("data-section") == name)?.InnerHtml;

    /// <summary>
    /// The links and forms that lead nowhere: a link made from a controller and an action that do not
    /// exist comes out with an empty address.
    /// </summary>
    public IReadOnlyList<string> DeadEnds =>
        _root.QuerySelectorAll("a[href=''], form[action='']").Select(element => Read(element) is { Length: > 0 } text ? text : element.OuterHtml).ToArray();

    private IElement One(string selector)
    {
        var found = _root.QuerySelectorAll(selector);
        if (found.Length == 1)
            return found[0];
        throw new XunitException(found.Length == 0
            ? $"Nothing on the page matches \"{selector}\". The page reads: {Text}"
            : $"{found.Length} elements match \"{selector}\", one was expected: {string.Join(" | ", found.Select(Read))}");
    }

    private static string Read(IElement element)
    {
        var copy = (IElement)element.Clone(deep: true);
        foreach (var unseen in copy.QuerySelectorAll("script, style, template").ToArray())
            unseen.Remove();
        return Spaces().Replace(copy.TextContent, " ").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public override string ToString() => Text;
}
