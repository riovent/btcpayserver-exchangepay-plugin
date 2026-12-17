using BTCPayServer.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>
/// Who is shown which exchange account took a payment. Account data is for those who may change the
/// store's settings: the line <see cref="ExchangePayPaymentMethodHandler.StripDetailsForNonOwner"/> draws
/// for the API is drawn here for the pages BTCPay Server shows to everybody who may look at invoices.
/// </summary>
public static class AccountDataViewers
{
    /// <summary>
    /// True when the visitor of this request may change the settings of the store. Asked once per request
    /// and store: BTCPay Server's list of invoices renders the plugin's view for every invoice it shows.
    /// A visitor of a page whose store is not known is not shown account data.
    /// </summary>
    public static async Task<bool> IncludesAsync(HttpContext http, IAuthorizationService authorization, string? storeId)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(authorization);
        if (string.IsNullOrWhiteSpace(storeId))
            return false;
        var key = (typeof(AccountDataViewers), storeId);
        if (http.Items[key] is bool known)
            return known;
        var allowed = (await authorization.AuthorizeAsync(http.User, storeId, Policies.CanModifyStoreSettings)).Succeeded;
        http.Items[key] = allowed;
        return allowed;
    }
}
