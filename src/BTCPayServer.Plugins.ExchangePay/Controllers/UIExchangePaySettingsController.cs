using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Exchanges;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>The store-wide choices: how payments are told apart, which account is next, and the waiting times.</summary>
public sealed class UIExchangePaySettingsController(
    StoreSettingsService storeSettings,
    AccountService accounts,
    ReservationService reservations,
    SettlementLedger ledger,
    ExchangePayAssets assets,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    [HttpGet("settings")]
    public async Task<IActionResult> Settings()
    {
        var settings = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
        return Page("Settings", await ModelAsync(StoreSettingsInput.From(settings), Section(settings.Settlement)));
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
            var stored = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
            return Page("Settings", await ModelAsync(input, Section(stored.Settlement)));
        }
        Success(StringLocalizer["The settings were saved. They apply to every address handed out from now on."].Value);
        return RedirectToAction(nameof(Settings), new { storeId = StoreId });
    }

    /// <summary>
    /// Saves the section "Settlement". Switching settlement on asks once whether to start from now: the
    /// form comes back with the question, and only the answer yes saves.
    /// </summary>
    [HttpPost("settings/settlement")]
    public async Task<IActionResult> Settlement(SettlementSettingsInput input)
    {
        if (UserId is not { } userId)
            return Forbid();
        var stored = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
        var wanted = JsonCopy(stored.Settlement);
        var unreadable = input.ApplyTo(wanted);
        // What is wrong is shown before the question about starting, not after the answer yes.
        var errors = unreadable.Concat(wanted.Validate().Select(e => (SettlementSettingsInput.FieldOf(e), e))).ToList();
        if (errors.Count == 0 && wanted.Enabled && !stored.Settlement.Enabled && !input.StartConfirmed)
        {
            ModelState.Clear();
            return Page("Settings", await ModelAsync(StoreSettingsInput.From(stored), Section(stored.Settlement, input, ask: true)));
        }
        if (errors.Count == 0)
            errors = (await ledger.SaveSettingsAsync(StoreId, wanted, userId, HttpContext.RequestAborted))
                .Select(e => (SettlementSettingsInput.FieldOf(e), e)).ToList();
        if (errors.Count > 0)
        {
            // Shown next to the fields of the section, not at the top of the page, which belongs to the other form.
            ModelState.Clear();
            return Page("Settings", await ModelAsync(StoreSettingsInput.From(stored), Section(stored.Settlement, input, errors: errors)));
        }
        Success(wanted.Enabled && !stored.Settlement.Enabled
            ? StringLocalizer["Settlement is switched on. Payments credited from now on are settled; payments credited before stay as they are."].Value
            : StringLocalizer["The settlement settings were saved."].Value);
        return RedirectToAction(nameof(Settings), new { storeId = StoreId });
    }

    private SettlementSectionViewModel Section(SettlementSettings stored, SettlementSettingsInput? typed = null, bool ask = false,
        IReadOnlyList<(string Field, string Error)>? errors = null) => new()
    {
        Input = typed ?? SettlementSettingsInput.From(stored),
        LedgerStartAt = stored.LedgerStartAt,
        Targets = assets.All.Select(a => a.Code).Order(StringComparer.Ordinal).ToList(),
        AskToStart = ask,
        Errors = (errors ?? []).GroupBy(e => e.Field)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(e => StringLocalizer[e.Error].Value).ToList())
    };

    private static SettlementSettings JsonCopy(SettlementSettings settings) =>
        JsonConvert.DeserializeObject<SettlementSettings>(JsonConvert.SerializeObject(settings))!;

    private async Task<StoreSettingsViewModel> ModelAsync(StoreSettingsInput input, SettlementSectionViewModel settlement)
    {
        var all = await accounts.ListAsync(StoreId, HttpContext.RequestAborted);
        var receiving = all.Where(a => a.CanReceive).ToList();
        settlement.MainAccounts = all.Where(a => a.Role == AccountRole.Main)
            .Select(a => new MainAccountOption(a.Id, a.Label, a.ExchangeName, a.Enabled))
            .ToList();
        var perNetwork = ExchangeRegistry.All.Where(d => d.NetworkKnownForEveryDeposit).ToList();
        var waiting = await reservations.CountWaitingInvoicesAsync(StoreId, HttpContext.RequestAborted);
        var own = (await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted)).Overrides;
        return new StoreSettingsViewModel
        {
            ExchangesWithOwnValues = ExchangeRegistry.All.Count(d => own.UsedBy(SettingLayer.Exchange, d.Id) > 0),
            AccountsWithOwnValues = all.Count(a => own.UsedFor(SettingLayer.Account, a.Id, a.Role == AccountRole.Main) > 0),
            StoreId = StoreId,
            Input = input,
            NetworkLockExchanges = perNetwork.Select(d => d.DisplayName).ToList(),
            NetworkLockAccounts = receiving
                .Where(a => perNetwork.Any(d => string.Equals(d.Id, a.Exchange, StringComparison.OrdinalIgnoreCase)))
                .Select(a => a.Label).ToList(),
            ReceivingAccounts = receiving.Count,
            WaitingInvoices = waiting,
            Settlement = settlement
        };
    }
}
