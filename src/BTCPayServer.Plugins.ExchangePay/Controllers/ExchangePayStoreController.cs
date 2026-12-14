using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// What every store page of the plugin shares. Only people who may change the store's settings get in, the
/// store comes from the route and is checked by BTCPay Server before an action runs, and every request that
/// changes something must carry the anti-forgery token.
/// </summary>
[Route(ExchangePayConstants.StoreRoutePrefix)]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyStoreSettings)]
[AutoValidateAntiforgeryToken]
public abstract class ExchangePayStoreController(IStringLocalizer stringLocalizer) : Controller
{
    protected IStringLocalizer StringLocalizer { get; } = stringLocalizer;

    /// <summary>How long a page waits for an exchange before it tells the merchant that no answer came.</summary>
    internal TimeSpan ExchangeTimeout { get; set; } = TimeSpan.FromSeconds(45);

    protected StoreData CurrentStore => HttpContext.GetStoreData();

    protected string StoreId => CurrentStore.Id;

    protected ViewResult Page(string name, object model) => View(ExchangePayConstants.PageViews + name + ".cshtml", model);

    protected void Success(string message) => TempData[WellKnownTempData.SuccessMessage] = message;

    protected void Failure(string message) => TempData[WellKnownTempData.ErrorMessage] = message;

    /// <summary>Something that did not go through, with what went wrong one line each.</summary>
    protected void Failure(string message, IEnumerable<string> details) =>
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Error,
            Message = string.Join("\n", new[] { message }.Concat(details))
        });

    /// <summary>A result that went through, with things the merchant should still read.</summary>
    protected void Warn(string message, IEnumerable<string> warnings) =>
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Warning,
            Message = string.Join("\n", new[] { message }.Concat(warnings))
        });

    /// <summary>Ends with the request or after <see cref="ExchangeTimeout"/>, whichever comes first.</summary>
    protected CancellationTokenSource ExchangeDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(ExchangeTimeout);
        return deadline;
    }

    /// <summary>True when the exchange was too slow, false when the visitor went away.</summary>
    protected bool TimedOut(OperationCanceledException _) => !HttpContext.RequestAborted.IsCancellationRequested;

    protected static string TimeoutText => ErrorText.Describe(new OperationCanceledException());
}
