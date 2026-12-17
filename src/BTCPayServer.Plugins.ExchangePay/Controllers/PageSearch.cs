using BTCPayServer.Client;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.GlobalSearch;
using BTCPayServer.Plugins.GlobalSearch.Views;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The plugin's pages in BTCPay Server's search: one entry for each page of the store at hand, under the
/// plugin's name, each for those who may open the page. Whoever types "deposits" or "settlement" at the
/// top of any page of BTCPay Server is led to the plugin's page.
/// <para>
/// BTCPay Server asks for the entries while it draws the top of every page of its own, and it takes an
/// exception that leaves a request with a plugin in its stack as that plugin's crash. So nothing is read
/// here, and no exception leaves: without the entries the search is BTCPay Server's own.
/// </para>
/// </summary>
public sealed class PageSearch(RemovalState removal, ILogger<PageSearch> logger) : ISearchResultItemProvider
{
    /// <summary>What the search writes beside each entry.</summary>
    public const string Category = ExchangePayConstants.DisplayName;

    /// <summary>A page of a store: its title as the page has it, the action that shows it, who may open it, and other words it is found by.</summary>
    private sealed record Entry(string Title, string Controller, string Action, string Policy, params string[] Aliases);

    private static readonly Entry[] Entries =
    [
        new("ExchangePay overview", "UIExchangePayOverview", nameof(UIExchangePayOverviewController.Overview), Policies.CanModifyStoreSettings,
            "Exchange", "Overview"),
        new("Exchange accounts", "UIExchangePayAccounts", nameof(UIExchangePayAccountsController.Accounts), Policies.CanModifyStoreSettings,
            "Exchange", "API key", "Connect"),
        new("Assets and networks", "UIExchangePayAssets", nameof(UIExchangePayAssetsController.Assets), Policies.CanModifyStoreSettings,
            "Exchange", "Coins", "Networks"),
        new("Names", "UIExchangePayNames", nameof(UIExchangePayNamesController.Names), Policies.CanModifyStoreSettings,
            "Exchange", "Asset names", "Network names"),
        new("Deposits", "UIExchangePayDeposits", nameof(UIExchangePayDepositsController.Deposits), Policies.CanModifyStoreSettings,
            "Exchange", "Unmatched", "Payments"),
        new("Gift cards", "UIExchangePayGiftCards", nameof(UIExchangePayGiftCardsController.GiftCards), Policies.CanModifyStoreSettings,
            "Exchange", "Gift card", "Codes", "Vouchers"),
        new("Settlement", "UIExchangePaySettlement", nameof(UIExchangePaySettlementController.Settlement), Policies.CanModifyStoreSettings,
            "Exchange", "Convert", "Sell", "Transfer", "Forward"),
        new("ExchangePay settings", "UIExchangePaySettings", nameof(UIExchangePaySettingsController.Settings), Policies.CanModifyStoreSettings,
            "Exchange", "Settings", "Configure"),
        new("Payout withdrawals", "UIExchangePayPayouts", nameof(UIExchangePayPayoutsController.Withdrawals), Policies.CanManagePayouts,
            "Exchange", "Payouts", "Withdrawals")
    ];

    public Task ProvideAsync(SearchResultItemProviderContext context, CancellationToken cancellationToken)
    {
        try
        {
            // The entries are the same whatever is typed: BTCPay Server sends them to the browser once, and
            // the browser looks through them. Asked with what was typed, the plugin has nothing to add.
            // Once the plugin's data is being removed its pages answer "not found", so nothing leads to them.
            if (context is not { Store: { } store, UserQuery: null } || removal.Begun)
                return Task.CompletedTask;
            var found = new List<ResultItemViewModel>(Entries.Length);
            foreach (var entry in Entries)
            {
                // The area is named because the page that asks may be in one, and an area stays in an address that names none.
                var address = context.Url.Action(entry.Action, entry.Controller, new { area = "", storeId = store.Id });
                // An entry without an address would lead nowhere.
                if (!string.IsNullOrEmpty(address))
                {
                    // BTCPay Server leaves out the entries whose permission the person lacks.
                    found.Add(new ResultItemViewModel
                    {
                        RequiredPolicy = entry.Policy, Title = entry.Title, Category = Category, Url = address, Aliases = [.. entry.Aliases]
                    });
                }
            }
            context.ItemResults.AddRange(found);
        }
        catch (Exception exception)
        {
            // The error's own text stays out of the log: nobody has checked what it holds.
            logger.LogWarning("The search was not given the plugin's pages ({Error})", exception.GetType().Name);
        }
        return Task.CompletedTask;
    }
}
