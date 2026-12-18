using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The exchange accounts of a store: list, order, connect, change, remove, test, refresh, and what each of
/// them lists at its exchange.
/// </summary>
public sealed partial class UIExchangePayAccountsController(
    AccountService accounts,
    StoreSettingsService storeSettings,
    ExchangePayAssets assets,
    StoreNames names,
    WalletsMenu menu,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    /// <summary>The longest text the list is searched for. A longer one is cut: no label is that long.</summary>
    public const int MaxSearchLength = 100;

    /// <summary>
    /// The store's accounts in the store's order, one page of them, narrowed to what the address asks for.
    /// A store has few accounts, so the list is narrowed here and not by the database. A value the page
    /// does not know narrows nothing.
    /// </summary>
    [HttpGet("accounts")]
    public async Task<IActionResult> Accounts(int skip = 0, int count = BasePagingViewModel.CountDefault, string? searchText = null,
        string? role = null, string? state = null)
    {
        var all = await accounts.ListAsync(StoreId, HttpContext.RequestAborted);
        var list = Read(skip, count, searchText, role, state);
        var shown = list.Of(all);
        skip = ListPaging.Start(list.Skip, list.Count, shown.Count);
        var places = all.Select((account, index) => (account.Id, index)).ToDictionary(a => a.Id, a => a.index + 1, StringComparer.Ordinal);
        var model = list.Model(StoreId, skip,
            shown.Skip(skip).Take(list.Count)
                .Select((account, index) => AccountRowViewModel.From(account, places[account.Id], first: skip + index == 0, last: skip + index == shown.Count - 1))
                .ToList(),
            all.Count, shown.Count);
        // The pager makes its links from the address of the request; what the page made of it goes over it.
        model.PaginationQuery = model.Route(page: false).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return Page("Accounts", model);
    }

    /// <summary>
    /// The new order of the rows a page showed, as the list sends it after a row was dragged. The page may
    /// show only some of the accounts: the ones a filter leaves, and of those one page. The address of the
    /// form says which list that was, so that the same list comes back.
    /// </summary>
    [HttpPost("accounts/reorder")]
    public async Task<IActionResult> Reorder([FromForm] string[]? order, [FromQuery] int skip = 0,
        [FromQuery] int count = BasePagingViewModel.CountDefault, [FromQuery] string? searchText = null, [FromQuery] string? role = null,
        [FromQuery] string? state = null)
    {
        var ids = (await accounts.ListAsync(StoreId, HttpContext.RequestAborted)).Select(a => a.Id).ToList();
        await accounts.ReorderAsync(StoreId, MergeOrder(ids, order ?? []), HttpContext.RequestAborted);
        Success(StringLocalizer["The order of the accounts was saved."].Value);
        return BackToList(Read(skip, count, searchText, role, state));
    }

    /// <summary>
    /// One step up or down, for browsers without JavaScript. In a narrowed list the step is past the next
    /// account the list shows: the two change places, and every account between them stays where it is.
    /// </summary>
    [HttpPost("accounts/{accountId}/move")]
    public async Task<IActionResult> Move(string accountId, string? direction, [FromQuery] int skip = 0,
        [FromQuery] int count = BasePagingViewModel.CountDefault, [FromQuery] string? searchText = null, [FromQuery] string? role = null,
        [FromQuery] string? state = null)
    {
        var all = await accounts.ListAsync(StoreId, HttpContext.RequestAborted);
        var ids = all.Select(a => a.Id).ToList();
        if (!ids.Contains(accountId))
            return NotFound();
        var list = Read(skip, count, searchText, role, state);
        var shown = list.Of(all).Select(a => a.Id).ToList();
        // An account the filter no longer leaves, changed in another window for instance, moves among all.
        if (!shown.Contains(accountId))
            shown = ids;
        var index = shown.IndexOf(accountId);
        var target = string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase) ? index - 1 : index + 1;
        if (target >= 0 && target < shown.Count)
        {
            (shown[index], shown[target]) = (shown[target], shown[index]);
            await accounts.ReorderAsync(StoreId, MergeOrder(ids, shown), HttpContext.RequestAborted);
        }
        return BackToList(list);
    }

    /// <summary>
    /// The whole order after some of the accounts were put in a new order among themselves. Those accounts
    /// keep the places they had between them and take them in their new order; every other account stays
    /// exactly where it is. An id the store does not have is left out, and of an id that comes twice the
    /// first counts, so nothing a browser sends can move an account the page did not show.
    /// </summary>
    /// <param name="all">Every account of the store, in the order it has.</param>
    /// <param name="shown">The accounts a page showed, in their new order.</param>
    internal static List<string> MergeOrder(IReadOnlyList<string> all, IEnumerable<string?> shown)
    {
        var known = all.ToHashSet(StringComparer.Ordinal);
        var moved = shown.Where(id => id is not null && known.Contains(id)).Select(id => id!).Distinct(StringComparer.Ordinal).ToList();
        var places = moved.ToHashSet(StringComparer.Ordinal);
        var next = 0;
        return all.Select(id => places.Contains(id) ? moved[next++] : id).ToList();
    }

    /// <summary>What an address says about the list: what narrows it, and which page of it is shown.</summary>
    private sealed record Shown(int Skip, int Count, string? Text, AccountRole? Role, string? State)
    {
        public List<AccountView> Of(IReadOnlyList<AccountView> all) =>
            all.Where(a => (Text is null || a.Label.Contains(Text, StringComparison.OrdinalIgnoreCase) ||
                            a.ExchangeName.Contains(Text, StringComparison.OrdinalIgnoreCase)) &&
                           (Role is null || a.Role == Role) &&
                           (State is null || AccountStates.Of(a) == State))
                .ToList();

        public AccountsViewModel Model(string storeId, int skip, IReadOnlyList<AccountRowViewModel> rows, int all, int? total) => new()
        {
            StoreId = storeId,
            Accounts = rows,
            All = all,
            Skip = skip,
            Count = Count,
            Total = total,
            SearchText = Text,
            Role = Role,
            State = State
        };
    }

    private static Shown Read(int skip, int count, string? searchText, string? role, string? state)
    {
        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
            text = text[..MaxSearchLength];
        AccountRole? known = Enum.GetValues<AccountRole>().Cast<AccountRole?>()
            .FirstOrDefault(r => string.Equals(AccountsViewModel.RoleValue(r!.Value), role?.Trim(), StringComparison.OrdinalIgnoreCase));
        return new Shown(Math.Max(0, skip), ListPaging.SizeOf(count), string.IsNullOrEmpty(text) ? null : text, known, AccountStates.Find(state));
    }

    /// <summary>Back to the list as the form that was sent showed it: the same filters, the same page.</summary>
    private RedirectToActionResult BackToList(Shown list)
    {
        var route = new RouteValueDictionary { ["storeId"] = StoreId };
        foreach (var (name, value) in list.Model(StoreId, list.Skip, [], 0, null).Route())
            route[name] = value;
        return RedirectToAction(nameof(Accounts), route);
    }

    [HttpGet("accounts/new")]
    public IActionResult NewAccount(string? exchange)
    {
        if (string.IsNullOrEmpty(exchange))
            return Page("ChooseExchange", new ExchangeChoiceViewModel
            {
                StoreId = StoreId,
                Exchanges = ExchangeRegistry.All.Select(d => new ExchangeOption(d.Id, d.DisplayName)).ToList()
            });
        if (ExchangeRegistry.Find(exchange) is not { } descriptor)
            return NotFound();
        return Page("EditAccount", Form(descriptor, null, null));
    }

    [HttpPost("accounts/new")]
    public async Task<IActionResult> NewAccount(AccountFormInput input)
    {
        ForgetTypedSecrets();
        if (ExchangeRegistry.Find(input.Exchange ?? "") is not { } descriptor)
            return NotFound();

        AccountResult result;
        try
        {
            using var deadline = ExchangeDeadline();
            result = await accounts.AddAsync(StoreId, new AccountInput
            {
                Exchange = descriptor.Id,
                Region = input.Region,
                Country = descriptor.WantsCountry ? input.Country : null,
                Label = input.Label,
                Role = input.Role ?? AccountRole.Receive,
                Enabled = input.Enabled,
                ApiKey = input.ApiKey ?? "",
                ApiSecret = input.ApiSecret ?? "",
                Passphrase = input.Passphrase,
                WebhookSecret = descriptor.Webhook is null ? null : input.WebhookSecret
            }, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            // Only the key test can run out of time, and it comes before anything is saved.
            ModelState.AddModelError(string.Empty, StringLocalizer["The exchange did not answer in time, so the key could not be checked. Nothing was saved. Try again."].Value);
            return Page("EditAccount", Form(descriptor, null, input));
        }

        if (!result.Ok)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error);
            return Page("EditAccount", Form(descriptor, null, input));
        }

        var saved = StringLocalizer["The {0} account was connected.", descriptor.DisplayName].Value;
        if (result.Warnings.Count > 0)
            Warn(saved, result.Warnings);
        else
            Success(saved);
        // An exchange that calls back still needs its address set up, which happens on the account's page.
        return descriptor.Webhook is null
            ? RedirectToAction(nameof(Accounts), new { storeId = StoreId })
            : RedirectToAction(nameof(EditAccount), new { storeId = StoreId, accountId = result.Account!.Id });
    }

    [HttpGet("accounts/{accountId}")]
    public async Task<IActionResult> EditAccount(string accountId)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account ||
            ExchangeRegistry.Find(account.Exchange) is not { } descriptor)
            return NotFound();
        return Page("EditAccount", await FormAsync(descriptor, account, null));
    }

    [HttpPost("accounts/{accountId}")]
    public async Task<IActionResult> EditAccount(string accountId, AccountFormInput input)
    {
        ForgetTypedSecrets();
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account ||
            ExchangeRegistry.Find(account.Exchange) is not { } descriptor)
            return NotFound();

        // Only a region the merchant really changed is sent on: a changed region makes the service test the key again.
        var currentRegion = account.Region ?? descriptor.Regions.FirstOrDefault()?.Id;
        var regionChanged = !string.IsNullOrWhiteSpace(input.Region) &&
                            !string.Equals(input.Region.Trim(), currentRegion, StringComparison.OrdinalIgnoreCase);
        // An account that becomes a main account is only read, so what the form said about selling and
        // withdrawing is not tested against its key: the role change ends both.
        var becomesMain = input.Role == AccountRole.Main && account.Role != AccountRole.Main;
        AccountResult result;
        try
        {
            using var deadline = ExchangeDeadline();
            result = await accounts.UpdateAsync(StoreId, accountId, new AccountUpdate
            {
                Label = input.Label ?? "",
                Enabled = input.Enabled,
                Role = input.Role,
                Region = regionChanged ? input.Region : null,
                Country = descriptor.WantsCountry ? input.Country ?? "" : null,
                // Empty fields keep what is saved.
                ApiKey = NullIfBlank(input.ApiKey),
                ApiSecret = NullIfBlank(input.ApiSecret),
                Passphrase = NullIfBlank(input.Passphrase),
                WebhookSecret = descriptor.Webhook is null ? null : NullIfBlank(input.WebhookSecret),
                ClearWebhookSecret = descriptor.Webhook is not null && input.RemoveWebhookSecret,
                // Only a form that showed the selling fields says anything about selling.
                MayTrade = input.SellingShown && !becomesMain ? input.MayTrade : null,
                SettlementTarget = input.SellingShown ? input.SettlementTarget?.Trim() ?? "" : null,
                // The same for sending funds out.
                MayWithdraw = input.ForwardingShown && !becomesMain ? input.MayWithdraw : null,
                ForwardNetworks = input.ForwardingShown
                    ? input.ForwardNetworks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList()
                    : null,
                // And for paying payouts.
                PayPayouts = input.PayingShown && !becomesMain ? input.PayPayouts : null,
                // And for gift cards.
                TakeGiftCards = input.GiftCardsShown && !becomesMain ? input.TakeGiftCards : null
            }, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            // Only the key test can run out of time, and it comes before anything is saved.
            ModelState.AddModelError(string.Empty, StringLocalizer["The exchange did not answer in time, so the key could not be checked. Nothing was saved. Try again."].Value);
            return Page("EditAccount", await FormAsync(descriptor, account, input));
        }

        if (!result.Ok)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error);
            return Page("EditAccount", await FormAsync(descriptor, account, input));
        }

        var saved = StringLocalizer["The account was saved."].Value;
        if (result.Warnings.Count > 0)
            Warn(saved, result.Warnings);
        else
            Success(saved);
        return RedirectToAction(nameof(EditAccount), new { storeId = StoreId, accountId });
    }

    /// <summary>
    /// Asks the exchange what a key may do. With an account and no typed key, the saved key is tested where
    /// it is kept; a typed key is tested as typed and then forgotten.
    /// </summary>
    [HttpPost("accounts/test-key")]
    public async Task<IActionResult> TestKey(AccountFormInput input)
    {
        ForgetTypedSecrets();
        AccountView? account = null;
        if (!string.IsNullOrEmpty(input.Id) &&
            (account = await accounts.GetAsync(StoreId, input.Id, HttpContext.RequestAborted)) is null)
            return NotFound();
        if (ExchangeRegistry.Find(account?.Exchange ?? input.Exchange ?? "") is not { } descriptor)
            return NotFound();

        var savedKey = account is not null && !input.HasTypedKey;
        KeyTestResult result;
        try
        {
            using var deadline = ExchangeDeadline();
            result = savedKey
                ? await accounts.TestStoredKeyAsync(StoreId, account!.Id, deadline.Token)
                : await accounts.TestKeyAsync(descriptor.Id, NullIfBlank(input.Region),
                    descriptor.WantsCountry ? input.Country : null,
                    new ExchangeCredentials(input.ApiKey?.Trim() ?? "", input.ApiSecret?.Trim() ?? "", NullIfBlank(input.Passphrase)),
                    deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            result = KeyTestResult.Failed(TimeoutText);
        }

        var test = KeyTestViewModel.From(result, savedKey, nothingToTest: account is null && !input.HasTypedKey);
        Response.Headers.CacheControl = "no-store";
        if (Request.Headers.XRequestedWith == "XMLHttpRequest")
            return PartialView(ExchangePayConstants.PageViews + "_KeyTest.cshtml", test);
        // The test stores what the saved key may do, so the part about selling is read again.
        if (savedKey)
            account = await accounts.GetAsync(StoreId, account!.Id, HttpContext.RequestAborted) ?? account;
        var form = account is null ? Form(descriptor, null, input) : await FormAsync(descriptor, account, input);
        form.KeyTest = test;
        return Page("EditAccount", form);
    }

    [HttpGet("accounts/{accountId}/delete")]
    public async Task<IActionResult> DeleteAccount(string accountId)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account)
            return NotFound();
        return View("Confirm", new ConfirmModel(
            StringLocalizer["Delete account"].Value,
            StringLocalizer["The {0} account \"{1}\" will be removed from this store. Payments already recorded stay as they are.", account.ExchangeName, account.Label].Value,
            StringLocalizer["Delete"].Value)
        {
            // The label is the merchant's own text: it is shown as text, whatever it contains.
            DescriptionHtml = false
        });
    }

    [HttpPost("accounts/{accountId}/delete")]
    public async Task<IActionResult> DeleteAccountPost(string accountId)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is null)
            return NotFound();
        var result = await accounts.DeleteAsync(StoreId, accountId, HttpContext.RequestAborted);
        if (result.Ok)
        {
            // The values the account had of its own go with it. The account is gone already, so the
            // request ending here must not leave them behind.
            await storeSettings.ChangeOverridesAsync(StoreId, own => own.Clear(SettingLayer.Account, accountId),
                own => own.Validate(SettingLayer.Account, accountId), CancellationToken.None);
            Success(StringLocalizer["The account was deleted."].Value);
        }
        else
            Failure(string.Join(" ", result.Errors));
        return RedirectToAction(nameof(Accounts), new { storeId = StoreId });
    }

    /// <summary>
    /// Makes a new webhook address. It is shown in the answer to this request and nowhere else: the saved
    /// token is never read back for a page.
    /// </summary>
    [HttpPost("accounts/{accountId}/webhook-token")]
    public async Task<IActionResult> NewWebhookToken(string accountId)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account ||
            ExchangeRegistry.Find(account.Exchange) is not { Webhook: not null } descriptor)
            return NotFound();
        if (await accounts.RegenerateWebhookTokenAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } token)
            return NotFound();

        var form = await FormAsync(descriptor, account, null);
        form.NewWebhookAddress = new WebhookAddressViewModel(WebhookAddress(accountId, token));
        Response.Headers.CacheControl = "no-store";
        return Page("EditAccount", form);
    }

    [HttpPost("accounts/{accountId}/refresh")]
    public async Task<IActionResult> RefreshAccount(string accountId)
    {
        if (await accounts.GetAsync(StoreId, accountId, HttpContext.RequestAborted) is not { } account)
            return NotFound();
        await RefreshAsync(account);
        return RedirectToAction(nameof(Accounts), new { storeId = StoreId });
    }

    /// <summary>
    /// Reads the account's assets and networks from the exchange again and leaves a message that says how
    /// it went, for whichever page asked.
    /// </summary>
    private async Task RefreshAsync(AccountView account)
    {
        string? error;
        try
        {
            using var deadline = ExchangeDeadline();
            error = await accounts.RefreshCatalogueAsync(StoreId, account.Id, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            // The read was not stopped: it belongs to the account and stores what it finds.
            Warn(StringLocalizer["The assets and networks of \"{0}\" are still being read from the exchange. They appear here when that is done; an error would show on the account.", account.Label].Value, []);
            return;
        }
        if (error is null)
            Success(StringLocalizer["The assets and networks of \"{0}\" were read again.", account.Label].Value);
        else
            Failure(StringLocalizer["The assets and networks of \"{0}\" could not be read: {1}", account.Label, error].Value);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    /// <summary>
    /// The form for an exchange. Of what the browser sent only the plain fields come back; keys, secrets
    /// and passphrases have to be typed again.
    /// </summary>
    private AccountFormViewModel Form(ExchangeDescriptor descriptor, AccountView? account, AccountFormInput? typed)
    {
        var wantsCountry = descriptor.WantsCountry;
        return new AccountFormViewModel
        {
            StoreId = StoreId,
            Id = account?.Id,
            Exchange = descriptor.Id,
            ExchangeName = descriptor.DisplayName,
            Regions = descriptor.Regions.Select(r => new ExchangeOption(r.Id, r.DisplayName)).ToList(),
            Region = NullIfBlank(typed?.Region) ?? account?.Region ?? descriptor.Regions.FirstOrDefault()?.Id,
            Label = typed is not null ? typed.Label : account?.Label,
            Role = typed?.Role ?? account?.Role ?? AccountRole.Receive,
            Enabled = typed?.Enabled ?? account?.Enabled ?? true,
            Country = wantsCountry ? (typed is not null ? typed.Country : account?.Country) : null,
            NeedsPassphrase = descriptor.RequiresPassphrase,
            WantsCountry = wantsCountry,
            HasWebhook = descriptor.Webhook is not null,
            KeyHints = descriptor.KeyHints,
            WebhookHints = descriptor.Webhook?.SetupHints ?? [],
            SavedKeyHint = account?.ApiKeyHint,
            HasSavedKey = account is not null,
            HasSavedPassphrase = account?.HasPassphrase ?? false,
            HasSavedWebhookSecret = account?.HasWebhookSecret ?? false,
            KeyRejected = account?.AuthFailedAt is not null,
            LastError = account?.LastError,
            LastErrorAt = account?.LastErrorAt,
            LastReadAt = account?.LastReadAt,
            CatalogueAt = account?.CatalogueAt,
            AssetCount = account is null ? 0 : AccountRowViewModel.From(account).AssetCount,
            WebhookAddressWithoutToken = account is not null && descriptor.Webhook is not null ? WebhookAddress(account.Id, "") : null
        };
    }

    /// <summary>The form of a saved account, with what it says about selling.</summary>
    private async Task<AccountFormViewModel> FormAsync(ExchangeDescriptor descriptor, AccountView account, AccountFormInput? typed)
    {
        var form = Form(descriptor, account, typed);
        // The light the account has in the menu, from where the menu has it, so that the two never differ.
        // Read anew: on this page a key is tested and the account is changed, and what the page says
        // about it must not be from a moment before.
        menu.Forget(StoreId);
        form.Standing = await menu.FindAsync(CurrentStore, account.Id, HttpContext.RequestAborted);
        // What the account sells for when it has no choice of its own: its exchange's where the store gave
        // the exchange one, the store's otherwise.
        var stored = await storeSettings.GetAsync(StoreId, HttpContext.RequestAborted);
        var forExchange = stored.EffectiveFor(descriptor.Id, null).Settlement;
        form.OwnValues = stored.Overrides.UsedFor(SettingLayer.Account, account.Id, account.Role == AccountRole.Main);
        form.ExchangeOwnValues = stored.Overrides.UsedFor(SettingLayer.Exchange, descriptor.Id, account.Role == AccountRole.Main);
        string? whyNot = null;
        if (account.Role == AccountRole.Main)
            whyNot = StringLocalizer["A main account only receives transfers. It does not sell."].Value;
        else if (account.Capabilities is null)
            whyNot = StringLocalizer["What this account may do has not been read from the exchange yet. Test the key or save the account to read it."].Value;
        else if (!account.Capabilities.SupportsTrading)
            whyNot = StringLocalizer["{0} does not let this account sell through its API, so it can't sell here.", descriptor.DisplayName].Value;
        var typedSelling = typed is { SellingShown: true };
        form.Selling = new SellingViewModel
        {
            CanSell = whyNot is null,
            WhyNot = whyNot,
            MayTrade = typedSelling ? typed!.MayTrade : account.MayTrade,
            SettlementTarget = (typedSelling ? typed!.SettlementTarget?.Trim().ToUpperInvariant() : account.SettlementTarget) ?? "",
            StoreTarget = forExchange.TargetAsset,
            TargetFromExchange = forExchange.SourceOf(SettingCatalog.TargetAsset) == SettingLayer.Exchange,
            Targets = assets.All.Select(a => a.Code).Order(StringComparer.Ordinal).ToList(),
            SecondFactorMayBeAsked = descriptor.SecondFactorMayBeAsked,
            Hints = whyNot is null ? descriptor.SellingKeyHints : [],
            KeyErrors = account.MayTrade ? account.KeyCheck.Errors : []
        };

        string? withdrawWhyNot = null;
        if (account.Role == AccountRole.Main)
            withdrawWhyNot = StringLocalizer["A main account only receives transfers. It does not withdraw."].Value;
        else if (account.Capabilities is null)
            withdrawWhyNot = StringLocalizer["What this account may do has not been read from the exchange yet. Test the key or save the account to read it."].Value;
        else if (!account.Capabilities.SupportsWithdrawal)
            withdrawWhyNot = StringLocalizer["{0} does not let this account withdraw through its API, so it can't send funds to the main account.", descriptor.DisplayName].Value;
        var typedForwarding = typed is { ForwardingShown: true };
        // A network that is chosen stays among the choices while the exchange has its withdrawals off, or
        // does not list it: a form without it would post the choice without it, and a choice that lost
        // its last network means any network.
        var book = await names.GetAsync(StoreId, HttpContext.RequestAborted);
        var listed = account.Catalogue
            .GroupBy(n => n.NetworkId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var networks = listed
            .Where(g => g.Value.Any(n => n.WithdrawEnabled) || account.ForwardNetworks.Contains(g.Key, StringComparer.OrdinalIgnoreCase))
            .Select(g =>
            {
                var name = book.Network(g.Key, g.Value[0].ChainName);
                return new ExchangeOption(g.Key, g.Value.Any(n => n.WithdrawEnabled)
                    ? name
                    : StringLocalizer["{0} (its withdrawals are off at the exchange now)", name].Value);
            })
            .Concat(account.ForwardNetworks
                .Where(id => !listed.ContainsKey(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => new ExchangeOption(id, StringLocalizer["{0} (the exchange does not list it now)", book.Network(id)].Value)))
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        form.Forwarding = new ForwardingViewModel
        {
            CanWithdraw = withdrawWhyNot is null,
            WhyNot = withdrawWhyNot,
            MayWithdraw = typedForwarding ? typed!.MayWithdraw : account.MayWithdraw,
            Networks = networks,
            Chosen = typedForwarding
                ? typed!.ForwardNetworks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList()
                : account.ForwardNetworks,
            Hints = withdrawWhyNot is null ? descriptor.SettlementKeyHints : [],
            KeyErrors = account.MayWithdraw ? account.KeyCheck.Errors : []
        };

        string? payWhyNot = null;
        if (account.Role == AccountRole.Main)
            payWhyNot = StringLocalizer[AccountService.MainDoesNotPayText].Value;
        else if (account.Capabilities is null)
            payWhyNot = StringLocalizer["What this account may do has not been read from the exchange yet. Test the key or save the account to read it."].Value;
        else if (!account.Capabilities.SupportsWithdrawal)
            payWhyNot = StringLocalizer["{0} does not let this account withdraw through its API, so it can't pay payouts.", descriptor.DisplayName].Value;
        else if (PayoutPlanner.FeeModeOf(descriptor.Id) is null)
            payWhyNot = StringLocalizer[PayoutPlanner.FeeModeUnknownText, descriptor.DisplayName].Value;
        form.Paying = new PayingViewModel
        {
            CanPay = payWhyNot is null,
            WhyNot = payWhyNot,
            // What the key check says against withdrawing stands in the section on sending, which this switch needs.
            PayPayouts = typed is { PayingShown: true } ? typed.PayPayouts : account.PayPayouts
        };

        // An exchange that redeems no gift cards has no part about them: there is nothing to decide.
        if (descriptor.GiftCards is { } giftCards)
        {
            var main = account.Role == AccountRole.Main;
            form.GiftCards = new GiftCardsViewModel
            {
                CanTake = !main,
                WhyNot = main ? StringLocalizer[AccountService.MainTakesNoGiftCardsText].Value : null,
                TakeGiftCards = typed is { GiftCardsShown: true } ? typed.TakeGiftCards : account.TakeGiftCards,
                ProductName = giftCards.ProductName,
                CodeLabel = giftCards.CodeLabel,
                Notes = giftCards.MerchantNotes,
                KeyHints = giftCards.KeyHints
            };
        }
        return form;
    }

    private string WebhookAddress(string accountId, string token) =>
        Request.GetAbsoluteRoot().TrimEnd('/') + "/" + ExchangePayConstants.WebhookRoute
            .Replace("{accountId}", Uri.EscapeDataString(accountId), StringComparison.Ordinal)
            .Replace("{token}", Uri.EscapeDataString(token), StringComparison.Ordinal);

    /// <summary>
    /// Model binding keeps what was posted so a form can show it again. For keys and secrets that is
    /// exactly what must not happen, so their entries are dropped before anything is rendered.
    /// </summary>
    private void ForgetTypedSecrets()
    {
        foreach (var field in AccountFormInput.SecretFields)
            ModelState.Remove(field);
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
