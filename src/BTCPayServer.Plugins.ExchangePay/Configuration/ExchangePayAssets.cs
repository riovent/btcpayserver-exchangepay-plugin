using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BTCPayServer.Payments;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>
/// The assets that have a payment method on this server, and the mapping between an asset and its payment
/// method id. Fixed at start-up, because BTCPay Server learns its payment methods when it starts.
/// </summary>
public sealed class ExchangePayAssets
{
    private readonly Dictionary<string, AssetDefinition> _byPaymentMethod;

    public ExchangePayAssets(AssetCatalog catalog, string? configurationError = null)
    {
        Catalog = catalog;
        ConfigurationError = configurationError;
        _byPaymentMethod = catalog.All.ToDictionary(a => IdOf(a.Code), a => a, StringComparer.OrdinalIgnoreCase);
    }

    public AssetCatalog Catalog { get; }
    public IReadOnlyList<AssetDefinition> All => Catalog.All;

    /// <summary>Set when the extra assets in the configuration could not be read and were ignored.</summary>
    public string? ConfigurationError { get; }

    /// <summary>
    /// Assets that got no payment method because BTCPay Server uses their code for a national currency
    /// (MNT is the Mongolian tögrög there). BTCPay would price and show such an asset as that currency.
    /// </summary>
    public IReadOnlyList<string> LeftOut => Catalog.Excluded;

    /// <summary>
    /// Builds the list from the value of <see cref="ExchangePayConstants.AssetsConfigKey"/>. A value that
    /// cannot be read is ignored as a whole: a typo must not stop the server from starting.
    /// </summary>
    /// <param name="reservedCodes">Currency codes BTCPay Server uses for something that is not a crypto asset.</param>
    public static ExchangePayAssets FromConfiguration(string? extraAssets, IReadOnlyCollection<string>? reservedCodes = null)
    {
        try
        {
            return new ExchangePayAssets(new AssetCatalog(AssetCatalog.ParseExtra(extraAssets), reservedCodes));
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return new ExchangePayAssets(new AssetCatalog(null, reservedCodes),
                $"The setting '{ExchangePayConstants.AssetsConfigKey}' was ignored: {ex.Message}");
        }
    }

    /// <summary>
    /// The codes BTCPay Server's own currency table lists as national currencies. Read from the table BTCPay
    /// ships, because that table decides how an amount in a code is priced and shown.
    /// </summary>
    public static IReadOnlyCollection<string> ReadFiatCodes()
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var provider = new AssemblyCurrencyDataProvider(typeof(BidAsk).Assembly, "BTCPayServer.Rating.Currencies.json");
            // The provider reads an embedded file and returns a finished task.
            foreach (var currency in provider.LoadCurrencyData(CancellationToken.None).GetAwaiter().GetResult())
            {
                if (!currency.Crypto && !string.IsNullOrWhiteSpace(currency.Code))
                    codes.Add(currency.Code.Trim().ToUpperInvariant());
            }
        }
        catch (Exception)
        {
            // Without BTCPay's table the codes the operating system knows are used instead, below.
        }
        if (codes.Count == 0)
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try
                {
                    codes.Add(new RegionInfo(culture.Name).ISOCurrencySymbol.ToUpperInvariant());
                }
                catch (ArgumentException)
                {
                }
            }
        }
        return codes;
    }

    public static string IdOf(string asset) => $"{asset.ToUpperInvariant()}-{ExchangePayConstants.PaymentMethodSuffix}";

    public static PaymentMethodId GetPaymentMethodId(string asset) => new(IdOf(asset));

    public static bool IsExchangePay(PaymentMethodId? paymentMethodId) =>
        paymentMethodId is not null && IsExchangePay(paymentMethodId.ToString());

    public static bool IsExchangePay(string? paymentMethodId) =>
        paymentMethodId is not null &&
        paymentMethodId.EndsWith("-" + ExchangePayConstants.PaymentMethodSuffix, StringComparison.OrdinalIgnoreCase);

    public bool TryGetAsset(PaymentMethodId? paymentMethodId, [NotNullWhen(true)] out AssetDefinition? asset) =>
        TryGetAsset(paymentMethodId?.ToString(), out asset);

    public bool TryGetAsset(string? paymentMethodId, [NotNullWhen(true)] out AssetDefinition? asset)
    {
        asset = null;
        return paymentMethodId is not null && _byPaymentMethod.TryGetValue(paymentMethodId.Trim(), out asset);
    }
}
