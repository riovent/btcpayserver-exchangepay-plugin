namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Says when something changed in this server process that what is kept in memory about a store was made
/// from: the store's exchange accounts, the list of assets and networks of one of them, or its settings.
/// Whoever keeps something about a store listens here, so that the three are named in one place and
/// nothing that is kept forgets one of them. Another server process on the same database changes them
/// too and tells nobody here, so what is kept needs a lifetime as well.
/// </summary>
public sealed class StoreChanges : IDisposable
{
    private readonly AccountService _accounts;
    private readonly CatalogueReader _catalogueReader;
    private readonly StoreSettingsService _settings;

    public StoreChanges(AccountService accounts, CatalogueReader catalogueReader, StoreSettingsService settings)
    {
        _accounts = accounts;
        _catalogueReader = catalogueReader;
        _settings = settings;
        _accounts.Changed += Tell;
        _catalogueReader.Stored += Tell;
        _settings.Changed += Tell;
    }

    /// <summary>Something of a store changed. Handed the store's id.</summary>
    public event Action<string>? Changed;

    public void Dispose()
    {
        _accounts.Changed -= Tell;
        _catalogueReader.Stored -= Tell;
        _settings.Changed -= Tell;
    }

    private void Tell(string storeId) => Changed?.Invoke(storeId);
}
