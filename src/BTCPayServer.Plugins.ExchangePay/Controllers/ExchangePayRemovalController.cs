using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The page that removes the plugin's data from the whole server, for the people who may change the
/// server's settings. It belongs to no store, and it is the one page of the plugin that goes on answering
/// while the removal runs: it shows how far the removal is.
/// </summary>
[Route(ExchangePayConstants.RemovalRoute)]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanModifyServerSettings)]
[AutoValidateAntiforgeryToken]
public sealed class ExchangePayRemovalController(PluginRemoval removal, IStringLocalizer stringLocalizer) : Controller
{
    private const string AskView = ExchangePayConstants.PageViews + "Remove.cshtml";
    private const string ProgressView = ExchangePayConstants.PageViews + "RemoveProgress.cshtml";

    [HttpGet("")]
    public async Task<IActionResult> Remove()
    {
        var progress = removal.Progress;
        // Once it has started the tables are going: nothing is counted any more.
        if (progress.Stage != RemovalStage.NotStarted)
            return View(ProgressView, progress);
        return View(AskView, new RemovalPageViewModel { Preview = await removal.PreviewAsync(HttpContext.RequestAborted) });
    }

    /// <summary>
    /// Starts the removal. The typed words are checked here, not only in the browser, and what is under
    /// way is counted again: the page the person read may be minutes old.
    /// </summary>
    [HttpPost("")]
    public async Task<IActionResult> Remove(RemovalInput input)
    {
        if (removal.Progress.Stage != RemovalStage.NotStarted)
            return RedirectToAction(nameof(Remove));

        var preview = await removal.PreviewAsync(HttpContext.RequestAborted);
        var errors = new List<string>();
        if (!string.Equals(input.Phrase?.Trim(), PluginRemoval.ConfirmationPhrase, StringComparison.Ordinal))
            errors.Add(stringLocalizer["Type {0} to say that you mean it. Nothing was removed.", PluginRemoval.ConfirmationPhrase].Value);
        if (preview.InTheWay && !input.Anyway)
            errors.Add(stringLocalizer["Something is still under way. Tick \"Remove anyway\" if it may be cut off. Nothing was removed."].Value);
        if (errors.Count > 0)
            return View(AskView, new RemovalPageViewModel { Preview = preview, Errors = errors, Anyway = input.Anyway });

        removal.Start();
        return RedirectToAction(nameof(Remove));
    }

    /// <summary>Starts a removal that stopped half way again. The person said that they mean it when it first started.</summary>
    [HttpPost("again")]
    public IActionResult Again()
    {
        if (removal.Progress.Stage == RemovalStage.Failed)
            removal.Start();
        return RedirectToAction(nameof(Remove));
    }
}
