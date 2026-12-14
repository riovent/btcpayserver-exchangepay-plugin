using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Exchanges;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>The store-wide choices: how payments are told apart, which account is next, and the waiting times.</summary>
public sealed class UIExchangePaySettingsController(
    StoreSettingsService storeSettings,
    AccountService accounts,
    ReservationService reservations,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    [HttpGet("settings")]
    public async Task<IActionResult> Settings()
    {
        var settings = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
        return Page("Settings", await ModelAsync(StoreSettingsInput.From(settings)));
    }

    [HttpPost("settings")]
    public async Task<IActionResult> Settings(StoreSettingsInput input)
    {
        // The stored settings are the base, so values this form does not show are kept.
        var settings = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
        var unreadable = input.ApplyTo(settings);
        // A field that could not be read kept its stored value, so the range check only speaks about the
        // others: the merchant gets everything that is wrong in one go.
        var errors = unreadable.Count > 0
            ? unreadable.Concat(settings.Validate()).ToList()
            : await storeSettings.SaveAsync(StoreId, settings, HttpContext.RequestAborted);
        if (errors.Count > 0)
        {
            ModelState.Clear();
            foreach (var error in errors)
                ModelState.AddModelError(string.Empty, StringLocalizer[error].Value);
            return Page("Settings", await ModelAsync(input));
        }
        Success(StringLocalizer["The settings were saved. They apply to every address handed out from now on."].Value);
        return RedirectToAction(nameof(Settings), new { storeId = StoreId });
    }

    private async Task<StoreSettingsViewModel> ModelAsync(StoreSettingsInput input)
    {
        var receiving = (await accounts.ListAsync(StoreId, HttpContext.RequestAborted))
            .Where(a => a.CanReceive)
            .ToList();
        var perNetwork = ExchangeRegistry.All.Where(d => d.NetworkKnownForEveryDeposit).ToList();
        var waiting = (await reservations.ListActiveAsync(StoreId, HttpContext.RequestAborted))
            .Select(r => r.InvoiceId).Distinct(StringComparer.Ordinal).Count();
        return new StoreSettingsViewModel
        {
            StoreId = StoreId,
            Input = input,
            NetworkLockExchanges = perNetwork.Select(d => d.DisplayName).ToList(),
            NetworkLockAccounts = receiving
                .Where(a => perNetwork.Any(d => string.Equals(d.Id, a.Exchange, StringComparison.OrdinalIgnoreCase)))
                .Select(a => a.Label).ToList(),
            ReceivingAccounts = receiving.Count,
            WaitingInvoices = waiting
        };
    }
}
