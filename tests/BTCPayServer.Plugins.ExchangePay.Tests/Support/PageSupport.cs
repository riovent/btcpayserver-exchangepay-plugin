using System.Security.Claims;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>Puts a controller where BTCPay Server would put it: a request with the store of the route already checked.</summary>
internal static class Pages
{
    public const string Root = "https://pay.example";
    /// <summary>The signed-in person of every armed page.</summary>
    public const string UserId = "user-pages";

    public static T Arm<T>(T controller, string storeId, StoreData? store = null) where T : ExchangePayPageController
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["storeId"] = storeId;
        http.SetStoreData(store ?? new StoreData { Id = storeId, StoreName = "Test store" });
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId)], "Test"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = http,
            RouteData = new RouteData(),
            ActionDescriptor = new ControllerActionDescriptor()
        };
        controller.TempData = new TempDataDictionary(http, new MemoryTempData());
        return controller;
    }

    public static T Model<T>(IActionResult result)
    {
        var view = result as ViewResult;
        if (view is null && result is PartialViewResult partial)
            return Assert.IsType<T>(partial.Model);
        Assert.NotNull(view);
        return Assert.IsType<T>(view.Model);
    }

    public static string ViewName(IActionResult result) => result switch
    {
        ViewResult view => view.ViewName ?? "",
        PartialViewResult partial => partial.ViewName ?? "",
        _ => throw new Xunit.Sdk.XunitException("Expected a view, got " + result.GetType().Name)
    };

    public static RedirectToActionResult Redirect(IActionResult result, string action)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(action, redirect.ActionName);
        return redirect;
    }

    /// <summary>Everything a view could print: the model, the view data, the posted values, the status message.</summary>
    public static string Everything(Controller controller, IActionResult result)
    {
        var parts = new List<string?>();
        switch (result)
        {
            case ViewResult view:
                parts.Add(JsonConvert.SerializeObject(view.Model));
                parts.AddRange(view.ViewData.Select(pair => pair.Key + "=" + JsonConvert.SerializeObject(pair.Value)));
                break;
            case PartialViewResult partial:
                parts.Add(JsonConvert.SerializeObject(partial.Model));
                break;
            case RedirectToActionResult redirect:
                parts.Add(JsonConvert.SerializeObject(redirect.RouteValues));
                break;
        }
        foreach (var (key, entry) in controller.ModelState)
        {
            parts.Add(key + "=" + entry.AttemptedValue + "|" + JsonConvert.SerializeObject(entry.RawValue));
            parts.AddRange(entry.Errors.Select(e => e.ErrorMessage));
        }
        parts.AddRange(controller.TempData.Select(pair => pair.Key + "=" + JsonConvert.SerializeObject(pair.Value)));
        parts.AddRange(controller.Response.Headers.Select(h => h.Key + "=" + h.Value));
        return string.Join("\n", parts);
    }

    public static string? StatusText(Controller controller) =>
        string.Join("\n", controller.TempData.Values.Select(v => v?.ToString()));

    /// <summary>The text of a warning: something went through or was left alone, and the merchant should read why.</summary>
    public static string Warning(Controller controller)
    {
        var model = controller.TempData.GetStatusMessageModel();
        Assert.NotNull(model);
        Assert.Equal(StatusMessageModel.StatusSeverity.Warning, model.Severity);
        return model.Message;
    }
}

internal sealed class MemoryTempData : ITempDataProvider
{
    private IDictionary<string, object> _values = new Dictionary<string, object>();
    public IDictionary<string, object> LoadTempData(HttpContext context) => _values;
    public void SaveTempData(HttpContext context, IDictionary<string, object> values) => _values = values;
}

/// <summary>A localiser without translations: the text comes back as written, with its values filled in.</summary>
internal sealed class PlainLocalizer : IStringLocalizer
{
    public LocalizedString this[string name] => new(name, name);
    public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));
    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
}
