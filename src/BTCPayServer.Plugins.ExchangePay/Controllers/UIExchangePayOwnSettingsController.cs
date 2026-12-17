using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The values an exchange, or one account, has in place of the store's. The store's settings hold for
/// every account; here the owner gives the accounts at one exchange, or a single account, other values
/// for the settings that can differ between them (<see cref="SettingCatalog"/>). An account's value comes
/// first, then its exchange's, then the store's. A field left empty has no value of its own.
/// </summary>
public sealed class UIExchangePayOwnSettingsController(
    StoreSettingsService storeSettings,
    AccountService accounts,
    SettlementLedger ledger,
    ExchangePayAssets assets,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    /// <summary>The longest text the list is searched for. A longer one is cut: no name is that long.</summary>
    public const int MaxSearchLength = 100;

    /// <summary>How many fields one save can carry. The page has one per setting; a form that sends more was not made by it.</summary>
    public const int MaxFields = 64;

    /// <summary>
    /// Every exchange and every account of the store, one page of them, narrowed to what the address asks
    /// for. There are eleven exchanges and at most some dozens of accounts, so the list is narrowed here
    /// and not by a database. A value the page does not know narrows nothing.
    /// </summary>
    [HttpGet("settings/own")]
    public async Task<IActionResult> OwnSettings(int skip = 0, int count = BasePagingViewModel.CountDefault, string? searchText = null,
        string? kind = null, string? state = null)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
            text = text[..MaxSearchLength];
        if (string.IsNullOrEmpty(text))
            text = null;
        var wantedKind = OwnSettingKinds.Find(kind);
        var wantedState = OwnSettingStates.Find(state);
        count = ListPaging.SizeOf(count);

        var stored = await storeSettings.GetAsync(StoreId, cancellationToken);
        var all = await accounts.ListAsync(StoreId, cancellationToken);
        var rows = new List<OwnSettingsRowViewModel>();
        foreach (var descriptor in ExchangeRegistry.All)
        {
            rows.Add(new OwnSettingsRowViewModel
            {
                Layer = SettingLayer.Exchange,
                Id = descriptor.Id,
                Name = descriptor.DisplayName,
                Accounts = all.Count(a => string.Equals(a.Exchange, descriptor.Id, StringComparison.OrdinalIgnoreCase)),
                Values = ValuesOf(stored, SettingLayer.Exchange, descriptor.Id, null)
            });
        }
        foreach (var account in all)
        {
            rows.Add(new OwnSettingsRowViewModel
            {
                Layer = SettingLayer.Account,
                Id = account.Id,
                Name = account.Label,
                ExchangeName = account.ExchangeName,
                Role = account.Role,
                Enabled = account.Enabled,
                Values = ValuesOf(stored, SettingLayer.Account, account.Id, account)
            });
        }

        var shown = rows.Where(row =>
            (text is null || row.Holds(text)) &&
            (wantedKind is null || OwnSettingKinds.Of(row.Layer) == wantedKind) &&
            (wantedState is null || (row.Values.Count > 0) == (wantedState == OwnSettingStates.WithValues))).ToList();
        skip = ListPaging.Start(Math.Max(0, skip), count, shown.Count);
        var model = new OwnSettingsViewModel
        {
            StoreId = StoreId,
            Rows = shown.Skip(skip).Take(count).ToList(),
            All = rows.Count,
            Skip = skip,
            Count = count,
            Total = shown.Count,
            SearchText = text,
            Kind = wantedKind,
            State = wantedState,
            Accounts = all.Count
        };
        // The pager makes its links from the address of the request; what the page made of it goes over it.
        model.PaginationQuery = model.Route(page: false).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return Page("OwnSettings", model);
    }

    [HttpGet("settings/own/exchange/{exchange}")]
    public async Task<IActionResult> ExchangeSettings(string exchange) =>
        await FindExchangeAsync(exchange) is { } target ? Page("EditOwnSettings", await ModelAsync(target, null, null)) : NotFound();

    /// <param name="input">The fields of the page. A setting the form did not send keeps what is stored for it.</param>
    [HttpPost("settings/own/exchange/{exchange}")]
    public async Task<IActionResult> ExchangeSettings(string exchange, OwnSettingsInput? input) =>
        await FindExchangeAsync(exchange) is { } target ? await SaveAsync(target, input) : NotFound();

    [HttpPost("settings/own/exchange/{exchange}/clear")]
    public async Task<IActionResult> ClearExchangeSettings(string exchange) =>
        await FindExchangeAsync(exchange) is { } target ? await ClearAsync(target) : NotFound();

    [HttpGet("settings/own/account/{accountId}")]
    public async Task<IActionResult> AccountSettings(string accountId) =>
        await FindAccountAsync(accountId) is { } target ? Page("EditOwnSettings", await ModelAsync(target, null, null)) : NotFound();

    /// <param name="input">The fields of the page. A setting the form did not send keeps what is stored for it.</param>
    [HttpPost("settings/own/account/{accountId}")]
    public async Task<IActionResult> AccountSettings(string accountId, OwnSettingsInput? input) =>
        await FindAccountAsync(accountId) is { } target ? await SaveAsync(target, input) : NotFound();

    [HttpPost("settings/own/account/{accountId}/clear")]
    public async Task<IActionResult> ClearAccountSettings(string accountId) =>
        await FindAccountAsync(accountId) is { } target ? await ClearAsync(target) : NotFound();

    /// <summary>What a page is about: an exchange, or one account of the store.</summary>
    /// <param name="Descriptor">The exchange, or the account's exchange. Null for an account whose exchange this version does not know.</param>
    private sealed record Target(SettingLayer Layer, string Id, string Name, string ExchangeId, string ExchangeName,
        ExchangeDescriptor? Descriptor, AccountView? Account)
    {
        public bool MainAccount => Account is { Role: AccountRole.Main };
    }

    private Task<Target?> FindExchangeAsync(string? exchange) =>
        Task.FromResult(ExchangeRegistry.Find(exchange?.Trim() ?? "") is { } descriptor
            ? new Target(SettingLayer.Exchange, descriptor.Id, descriptor.DisplayName, descriptor.Id, descriptor.DisplayName, descriptor, null)
            : null);

    private async Task<Target?> FindAccountAsync(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId) ||
            await accounts.GetAsync(StoreId, accountId.Trim(), HttpContext.RequestAborted) is not { } account)
            return null;
        return new Target(SettingLayer.Account, account.Id, account.Label, account.Exchange, account.ExchangeName,
            ExchangeRegistry.Find(account.Exchange), account);
    }

    /// <summary>
    /// The settings a page has a field for. A main account takes no payments and sells nothing, so it gets
    /// only the ones that do something for it: a field that changes nothing is not shown.
    /// </summary>
    private static IEnumerable<SettingDefinition> DefinitionsFor(SettingLayer layer, bool mainAccount) =>
        SettingCatalog.All.Where(definition => definition.Allows(layer) && (!mainAccount || definition.ForMainAccount));

    /// <summary>The values an exchange or an account has of its own that are in use, in the order of the page.</summary>
    private List<OwnValueViewModel> ValuesOf(ExchangePayStoreSettings stored, SettingLayer layer, string id, AccountView? account)
    {
        var own = stored.Overrides.Of(layer, id);
        var values = new List<OwnValueViewModel>();
        foreach (var definition in DefinitionsFor(layer, account is { Role: AccountRole.Main }))
        {
            if (own.TryGetValue(definition.Key, out var text) && definition.Check(text) is null)
                values.Add(new OwnValueViewModel(definition.Key, StringLocalizer[definition.Label].Value, Shown(definition, text.Trim())));
        }
        return values;
    }

    /// <summary>A stored value in the page's words: a choice by its name, a number with what it counts.</summary>
    private string Shown(SettingDefinition definition, string text)
    {
        if (text.Length == 0)
            return StringLocalizer[definition.WithoutValue ?? "No value"].Value;
        if (definition.Choices.FirstOrDefault(choice => choice.Value == text) is { } chosen)
            return StringLocalizer[chosen.Label].Value;
        return definition.Unit is { } unit ? $"{text} {StringLocalizer[unit].Value}" : text;
    }

    /// <summary>A value as it is stored: a number without what does not change it, an asset's code in capitals.</summary>
    private static string Canonical(SettingDefinition definition, string text)
    {
        var scratch = new ExchangePayStoreSettings();
        return definition.TryApply(scratch, text) ? definition.Read(scratch) : text;
    }

    private async Task<IActionResult> SaveAsync(Target target, OwnSettingsInput? input)
    {
        var definitions = DefinitionsFor(target.Layer, target.MainAccount).ToDictionary(d => d.Key, StringComparer.Ordinal);
        // What the form sent for the settings this page has a field for. Anything else it sent is not written.
        var sent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in (input?.Values ?? []).Where(field => field is not null).Take(MaxFields))
        {
            var key = field.Key?.Trim();
            if (key is not null && definitions.ContainsKey(key))
                sent.TryAdd(key, field.Value?.Trim() ?? "");
        }

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in sent)
        {
            if (text.Length == 0)
                continue;
            var definition = definitions[key];
            var wrong = text.Length > SettingOverrides.MaxValueLength ? "The value is too long." : definition.Check(text);
            // Only this server knows which assets it has.
            if (wrong is null && key == SettingCatalog.TargetAsset && assets.Catalog.Find(Canonical(definition, text)) is null)
                wrong = $"{Canonical(definition, text)} is not an asset this server knows.";
            if (wrong is not null)
                errors[key] = wrong;
        }
        if (errors.Count == 0)
        {
            var judged = sent.Keys.ToHashSet(StringComparer.Ordinal);
            var refused = await storeSettings.ChangeOverridesAsync(StoreId, own =>
            {
                foreach (var (key, text) in sent)
                    own.Set(target.Layer, target.Id, key, text.Length == 0 ? null : Canonical(definitions[key], text));
            }, own => own.Validate(target.Layer, target.Id, judged), HttpContext.RequestAborted);
            if (refused.Count == 0)
            {
                // A limit or a switch that kept a pool from being planned may be different now.
                await ledger.PlanStoreNowAsync(StoreId, CancellationToken.None);
                Success(StringLocalizer["The values were saved and hold from now on. An invoice that is open keeps the address and the amount it was given."].Value);
                return BackTo(target);
            }
            ModelState.Clear();
            foreach (var error in refused)
                ModelState.AddModelError(string.Empty, StringLocalizer[error].Value);
            return Page("EditOwnSettings", await ModelAsync(target, sent, errors));
        }

        ModelState.Clear();
        // In the order of the page.
        foreach (var definition in DefinitionsFor(target.Layer, target.MainAccount))
        {
            if (errors.TryGetValue(definition.Key, out var error))
                ModelState.AddModelError(string.Empty, $"{StringLocalizer[definition.Label].Value}: {StringLocalizer[error].Value}");
        }
        return Page("EditOwnSettings", await ModelAsync(target, sent, errors));
    }

    private async Task<IActionResult> ClearAsync(Target target)
    {
        await storeSettings.ChangeOverridesAsync(StoreId, own => own.Clear(target.Layer, target.Id),
            own => own.Validate(target.Layer, target.Id), HttpContext.RequestAborted);
        await ledger.PlanStoreNowAsync(StoreId, CancellationToken.None);
        Success(target.Layer == SettingLayer.Exchange
            ? StringLocalizer["{0} has no values of its own any more. The store's values hold for its accounts, but for accounts that have their own.", target.Name].Value
            : StringLocalizer["The account \"{0}\" has no values of its own any more. The values of its exchange and of the store hold for it.", target.Name].Value);
        return BackTo(target);
    }

    private IActionResult BackTo(Target target) => target.Layer == SettingLayer.Exchange
        ? RedirectToAction(nameof(ExchangeSettings), new { storeId = StoreId, exchange = target.Id })
        : RedirectToAction(nameof(AccountSettings), new { storeId = StoreId, accountId = target.Id });

    /// <param name="typed">What a form that could not be saved held, by setting: its fields are shown as they were typed.</param>
    /// <param name="errors">What is wrong with what was typed, by setting.</param>
    private async Task<OwnSettingsEditViewModel> ModelAsync(Target target, IReadOnlyDictionary<string, string>? typed,
        IReadOnlyDictionary<string, string>? errors)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var stored = await storeSettings.GetAsync(StoreId, cancellationToken);
        var all = await accounts.ListAsync(StoreId, cancellationToken);
        var own = stored.Overrides.Of(target.Layer, target.Id);
        // What holds without a value of its own: for an exchange the store's values, for an account the
        // store's with the ones of its exchange over them.
        var above = target.Layer == SettingLayer.Account ? stored.EffectiveFor(target.ExchangeId, null) : stored;

        var groups = new List<OwnSettingGroupViewModel>();
        foreach (var definition in DefinitionsFor(target.Layer, target.MainAccount))
        {
            if (groups.LastOrDefault() is not { } group || group.Group != definition.Group)
            {
                group = new OwnSettingGroupViewModel
                {
                    Group = definition.Group,
                    Title = StringLocalizer[TitleOf(definition.Group)].Value,
                    Note = GroupNote(definition.Group, target, stored)
                };
                groups.Add(group);
            }
            own.TryGetValue(definition.Key, out var kept);
            var field = typed is not null && typed.TryGetValue(definition.Key, out var typedText) ? typedText : kept ?? "";
            string? error = null;
            if (errors is not null && errors.TryGetValue(definition.Key, out var wrong))
                error = StringLocalizer[wrong].Value;
            else if (typed is null && kept is not null && definition.Check(kept) is not null)
                error = StringLocalizer["This stored value can't be used, so the value above holds. Correct it or empty the field."].Value;
            var aboveText = definition.Read(above);
            group.Rows.Add(new OwnSettingViewModel
            {
                Key = definition.Key,
                Label = StringLocalizer[definition.Label].Value,
                Help = StringLocalizer[definition.Help].Value,
                Kind = definition.Kind,
                Unit = definition.Unit is { } unit ? StringLocalizer[unit].Value : null,
                Range = definition.Range,
                Choices = ChoicesOf(definition),
                Own = field,
                Above = aboveText,
                AboveShown = Shown(definition, aboveText),
                AboveFrom = above.SourceOf(definition.Key),
                Note = NoteOf(definition, target, stored),
                Advice = AdviceOf(definition, target),
                Error = error
            });
        }

        return new OwnSettingsEditViewModel
        {
            StoreId = StoreId,
            Layer = target.Layer,
            Id = target.Id,
            Name = target.Name,
            ExchangeId = target.ExchangeId,
            ExchangeName = target.ExchangeName,
            MainAccount = target.MainAccount,
            Groups = groups,
            HasOwn = own.Count > 0,
            ExchangeOwn = target.Layer == SettingLayer.Account ? stored.Overrides.UsedFor(SettingLayer.Exchange, target.ExchangeId, target.MainAccount) : 0,
            AccountsThere = target.Layer == SettingLayer.Exchange
                ? all.Where(a => string.Equals(a.Exchange, target.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(a => new OwnSettingsAccountLink(a.Id, a.Label, ValuesOf(stored, SettingLayer.Account, a.Id, a).Count)).ToList()
                : [],
            StoreWide = SettingCatalog.StoreWide
                .Select(setting => new StoreWideSetting(StringLocalizer[setting.Label].Value, StringLocalizer[setting.Why].Value)).ToList()
        };
    }

    private static string TitleOf(SettingGroup group) => group switch
    {
        SettingGroup.Receiving => "Taking payments",
        SettingGroup.Reading => "Reading the account",
        SettingGroup.Conversion => "Selling what was received",
        _ => "Sending to the main account"
    };

    /// <summary>The values a choice has, with their names in the page's language. The assets are this server's.</summary>
    private IReadOnlyList<SettingChoice> ChoicesOf(SettingDefinition definition)
    {
        if (definition.Key == SettingCatalog.TargetAsset)
            return assets.All.Select(a => a.Code).Order(StringComparer.Ordinal).Select(code => new SettingChoice(code, code)).ToList();
        return definition.Choices.Select(choice => new SettingChoice(choice.Value, StringLocalizer[choice.Label].Value)).ToList();
    }

    /// <summary>Why nothing in a part of the page has an effect right now, or null.</summary>
    private string? GroupNote(SettingGroup group, Target target, ExchangePayStoreSettings stored)
    {
        if (group is not (SettingGroup.Conversion or SettingGroup.Forwarding))
            return null;
        if (!stored.Settlement.Enabled)
            return StringLocalizer["Settlement is switched off for the store, so nothing is sold or sent now, whatever is set here."].Value;
        if (group == SettingGroup.Conversion)
        {
            if (target.Descriptor is { SellingKeyHints.Count: 0 })
                return StringLocalizer["{0} does not sell through its API, so these values change nothing there.", target.ExchangeName].Value;
            if (target.Account is { MayTrade: false })
                return StringLocalizer["This account is not allowed to sell, so these values change nothing until it is. The switch is on the account's page."].Value;
            return null;
        }
        if (string.IsNullOrEmpty(stored.Settlement.MainAccountId))
            return StringLocalizer["The store has no main account chosen, so nothing is sent now, whatever is set here."].Value;
        if (target.Account is { MayWithdraw: false })
            return StringLocalizer["This account is not allowed to send funds out, so these values change nothing until it is. The switch is on the account's page."].Value;
        return null;
    }

    /// <summary>Why a value for one setting changes nothing right now, or what bounds it. Null when there is nothing to say.</summary>
    private string? NoteOf(SettingDefinition definition, Target target, ExchangePayStoreSettings stored)
    {
        switch (definition.Key)
        {
            case SettingCatalog.LockScope when target.Descriptor is { NetworkKnownForEveryDeposit: false }:
                return StringLocalizer["{0} does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever is chosen here.", target.ExchangeName].Value;
            case SettingCatalog.MaxAmountSlots when stored.Mode != MatchMode.ExactAmount:
                return StringLocalizer["The store takes one invoice per account now, so this changes nothing until payments are told apart by the amount."].Value;
            case SettingCatalog.PollSeconds when target.Descriptor is { } descriptor:
                return StringLocalizer["{0} is never read more often than every {1} seconds, whatever is set here.", target.ExchangeName, (int)descriptor.MinPollInterval.TotalSeconds].Value;
            case SettingCatalog.PushedPollSeconds when target.Descriptor is { Push: PushSupport.None }:
                return StringLocalizer["{0} does not report deposits by itself, so this changes nothing there.", target.ExchangeName].Value;
            default:
                return null;
        }
    }

    /// <summary>What the plugin would choose for a setting at this exchange, with the reason. Null when it has no advice.</summary>
    private string? AdviceOf(SettingDefinition definition, Target target)
    {
        if (definition.Key == SettingCatalog.LockScope && target.Descriptor is { NetworkKnownForEveryDeposit: true })
            return StringLocalizer["Suggested for {0}: the asset on one network. {0} says on which network every deposit arrived, so more invoices can wait on one account at the same time.", target.ExchangeName].Value;
        return null;
    }
}
