using BTCPayServer.Data;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Where the plugin reads a store's payment method settings outside a request, and where its pages save them.</summary>
public interface IStoreGateway
{
    /// <summary>The store as BTCPay Server holds it now. Null when there is no such store (any more).</summary>
    Task<StoreData?> FindAsync(string storeId, CancellationToken cancellationToken = default);

    /// <summary>Saves the store as it is now, the way BTCPay Server's own settings pages do.</summary>
    Task SaveAsync(StoreData store, CancellationToken cancellationToken = default);

    /// <summary>
    /// The names the pages use for the store's users, by user id: their e-mail address. A user who is no
    /// longer on the store is not in it.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> UserNamesAsync(string storeId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.Ordinal));
}

/// <summary>Reads and saves through BTCPay Server's repository, which also tells the rest of the server about a change.</summary>
public sealed class BTCPayStoreGateway(StoreRepository stores) : IStoreGateway
{
    public Task<StoreData?> FindAsync(string storeId, CancellationToken cancellationToken = default) => stores.FindStore(storeId);

    public Task SaveAsync(StoreData store, CancellationToken cancellationToken = default) => stores.UpdateStore(store);

    public async Task<IReadOnlyDictionary<string, string>> UserNamesAsync(string storeId, CancellationToken cancellationToken = default)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in await stores.GetStoreUsers(storeId))
            if (!string.IsNullOrEmpty(user.Id) && !string.IsNullOrEmpty(user.Email))
                names[user.Id] = user.Email;
        return names;
    }
}
