using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using InvoiceStatus = BTCPayServer.Client.Models.InvoiceStatus;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

public enum SelectNetworkStatus
{
    /// <summary>The prompt shows the network's address now.</summary>
    Selected,
    /// <summary>The prompt already showed this network; nothing changed.</summary>
    Unchanged,
    /// <summary>No such invoice or payment method.</summary>
    NotFound,
    /// <summary>The invoice can't be paid with this any more, or the request makes no sense.</summary>
    Rejected,
    /// <summary>Nothing can be reserved right now; trying again later can work.</summary>
    Unavailable,
    /// <summary>Too many requests for this invoice.</summary>
    Throttled
}

/// <param name="Text">What to tell the payer when the network was not selected.</param>
public sealed record SelectNetworkResult(SelectNetworkStatus Status, PayerText? Text, ExchangePayPromptDetails? Details)
{
    public bool Ok => Status is SelectNetworkStatus.Selected or SelectNetworkStatus.Unchanged;

    /// <summary><see cref="Text"/> in English.</summary>
    public string? Message => Text?.ToString();
}

/// <summary>
/// The part of the checkout that knows BTCPay Server's invoices: lists the networks of a prompt, turns a
/// picked network into a reservation and writes the result into the invoice.
/// </summary>
public sealed class ExchangePayPromptService(
    ExchangePayAssets assets,
    AccountService accounts,
    StoreSettingsService storeSettings,
    StoreNames names,
    ReservationService reservations,
    InvoiceRepository invoices,
    StoreRepository stores,
    EventAggregator events,
    TimeProvider time,
    ILogger<ExchangePayPromptService> logger)
{
    /// <summary>What a payer reads when the checkout page asked too often, whichever limit said so.</summary>
    public const string TooManyRequestsText = "Too many requests. Please wait a moment and try again.";

    private readonly KeyedLock _invoiceLocks = new();

    /// <summary>
    /// The networks a payer can pick for an asset in a store right now, under the names the store shows.
    /// Reads no exchange.
    /// </summary>
    public async Task<IReadOnlyList<PromptNetwork>> ListNetworksAsync(string storeId, string asset, ExchangePayAssetConfig config,
        CancellationToken cancellationToken = default)
    {
        var receiving = await accounts.GetReceivingCataloguesAsync(storeId, cancellationToken);
        var book = await names.GetAsync(storeId, cancellationToken);
        return NetworkOptions.List(receiving, asset, config, book);
    }

    /// <summary>What the store calls an asset right now: its owner's name, else what its exchange accounts call it.</summary>
    public async Task<string> AssetNameAsync(string storeId, AssetDefinition asset, CancellationToken cancellationToken = default) =>
        (await names.GetAsync(storeId, cancellationToken)).Asset(asset.Code);

    /// <summary>The exchanges whose gift cards the store takes right now. Reads no exchange.</summary>
    public Task<IReadOnlyList<string>> GiftCardsAsync(string storeId, CancellationToken cancellationToken = default) =>
        accounts.GiftCardExchangesAsync(storeId, cancellationToken);

    /// <summary>
    /// Writes into a prompt which gift cards its checkout offers. They are read once, when the prompt is
    /// made, like its networks: the page of an invoice is drawn without a read of the store's accounts.
    /// </summary>
    public static void OfferGiftCards(PaymentPrompt prompt, IReadOnlyList<string> exchanges)
    {
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        details.GiftCards = exchanges.Count == 0 ? null : exchanges.ToList();
        prompt.Details = ExchangePayJson.ToToken(details);
    }

    // Whatever writes a prompt's details anew keeps the gift cards it offered: a pick of a network, a
    // change of it and a renewal are not the moment the store's accounts are read for them.
    private static List<string>? GiftCardsOf(PaymentPrompt prompt) =>
        prompt.Details is JObject ? ExchangePayJson.ParsePromptDetails(prompt.Details).GiftCards : null;

    /// <summary>The decimals of a prompt: coarse when payments are told apart by their amount.</summary>
    public static int DivisibilityFor(AssetDefinition asset, MatchMode mode) =>
        mode == MatchMode.ExactAmount ? asset.ExactDecimals : asset.Decimals;

    /// <summary>
    /// What the payer is asked to send for an amount slot: the amount still due plus the slot's extra units.
    /// Leaves the slot's tweak fee on the prompt.
    /// </summary>
    public static decimal AmountForSlot(PaymentPrompt prompt, AssetDefinition asset, int slot)
    {
        prompt.TweakFee = 0m;
        prompt.PaymentMethodFee = 0m;
        if (slot > 0)
            prompt.AddTweakFee(slot * SlotAllocator.Unit(asset.ExactDecimals));
        return prompt.Calculate().Due;
    }

    /// <summary>
    /// Reserves an account for the invoice on a network and, when that worked, puts address and amount into
    /// the prompt. The prompt is not saved here.
    /// </summary>
    /// <param name="assetName">What the store calls the asset, to be kept with the prompt.</param>
    public async Task<ReserveResult> ReserveAsync(InvoiceEntity invoice, PaymentPrompt prompt, AssetDefinition asset, string networkId,
        ExchangePayAssetConfig config, ExchangePayStoreSettings settings, IReadOnlyList<PromptNetwork> networks, string? assetName, bool renewal,
        CancellationToken cancellationToken = default)
    {
        var exact = settings.Mode == MatchMode.ExactAmount;
        // Payments are told apart by their exact amount, so the invoice must have one.
        if (exact && (invoice.Price <= 0m || invoice.IsUnsetTopUp()))
            return new ReserveResult(ReserveOutcome.AmountRequired, null, null, null);

        prompt.Currency = asset.Code;
        prompt.Divisibility = DivisibilityFor(asset, settings.Mode);
        prompt.RateDivisibility = null;
        var result = await reservations.ReserveAsync(new ReserveRequest
        {
            StoreId = invoice.StoreId,
            InvoiceId = invoice.Id,
            PaymentMethodId = prompt.PaymentMethodId.ToString(),
            Asset = asset.Code,
            NetworkId = networkId,
            InvoiceExpiresAt = invoice.ExpirationTime,
            MonitoringUntil = invoice.MonitoringExpiration,
            TolerancePercent = (decimal)Math.Clamp(invoice.PaymentTolerance, 0d, 100d),
            Config = config,
            AmountForSlot = exact ? slot => AmountForSlot(prompt, asset, slot) : null,
            Renewal = renewal
        }, cancellationToken);
        if (result.Reservation is { } reservation)
            Apply(prompt, asset, reservation, result.Account, networks, assetName);
        return result;
    }

    /// <summary>Writes a reservation into a prompt: destination, tweak fee and details.</summary>
    public static void Apply(PaymentPrompt prompt, AssetDefinition asset, Data.ReservationData reservation, Data.AccountData? account,
        IReadOnlyList<PromptNetwork> networks, string? assetName = null)
    {
        prompt.Currency = asset.Code;
        prompt.Divisibility = DivisibilityFor(asset, reservation.Mode);
        prompt.RateDivisibility = null;
        // A deposit to an exchange costs the merchant nothing: the only "fee" is the amount slot's extra units.
        prompt.TweakFee = 0m;
        prompt.PaymentMethodFee = 0m;
        if (reservation is { Mode: MatchMode.ExactAmount, AmountSlot: > 0 })
            prompt.AddTweakFee(reservation.AmountSlot * SlotAllocator.Unit(asset.ExactDecimals));

        var option = networks.FirstOrDefault(n => n.Id == reservation.NetworkId);
        prompt.Destination = reservation.Address;
        prompt.Details = ExchangePayJson.ToToken(new ExchangePayPromptDetails
        {
            Asset = asset.Code,
            AssetName = NameBook.Clean(assetName),
            Networks = networks.ToList(),
            ReservationId = reservation.Id,
            NetworkId = reservation.NetworkId,
            NetworkName = option?.Name ?? NetworkCatalog.DisplayName(reservation.NetworkId, reservation.Chain),
            Address = reservation.Address,
            Memo = string.IsNullOrEmpty(reservation.Memo) ? null : reservation.Memo,
            Mode = reservation.Mode,
            AmountSlot = reservation.AmountSlot,
            ExpectedAmount = reservation.ExpectedAmount,
            MinDeposit = option?.MinDeposit,
            Exchange = account?.Exchange ?? reservation.AccountKey.Split(':')[0],
            AccountId = reservation.AccountId,
            AccountLabel = account?.Label,
            GiftCards = GiftCardsOf(prompt)
        });
    }

    /// <summary>An active prompt that waits for the payer to pick a network.</summary>
    public static void ApplyNoSelection(PaymentPrompt prompt, AssetDefinition asset, MatchMode mode, IReadOnlyList<PromptNetwork> networks,
        string? assetName = null)
    {
        prompt.Currency = asset.Code;
        prompt.Divisibility = DivisibilityFor(asset, mode);
        prompt.RateDivisibility = null;
        prompt.TweakFee = 0m;
        prompt.PaymentMethodFee = 0m;
        prompt.Destination = null;
        prompt.Details = ExchangePayJson.ToToken(new ExchangePayPromptDetails
        {
            Asset = asset.Code,
            AssetName = NameBook.Clean(assetName),
            Networks = networks.ToList(),
            GiftCards = GiftCardsOf(prompt)
        });
    }

    /// <summary>
    /// The payer picked a network. Safe to call by anyone who knows the invoice id, as often as they like:
    /// everything is checked again here and the same network gives the same reservation.
    /// </summary>
    /// <param name="throttle">Asked before anything costly happens. False refuses the request.</param>
    public async Task<SelectNetworkResult> SelectNetworkAsync(string invoiceId, string paymentMethodId, string? network,
        Func<Task<bool>>? throttle = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(invoiceId) || invoiceId.Length > 128 || !assets.TryGetAsset(paymentMethodId, out var asset))
            return new SelectNetworkResult(SelectNetworkStatus.NotFound, null, null);
        var networkId = network is { Length: <= 64 } ? ExchangePayAssetConfig.NormalizeNetworkId(network) : null;
        if (networkId is null)
            return Rejected(new PayerText("Unknown network."));
        var pmi = ExchangePayAssets.GetPaymentMethodId(asset.Code);

        // The cheap answer first: the prompt already shows this network.
        var invoice = await invoices.GetInvoice(invoiceId);
        if (Check(invoice, pmi, out var prompt) is { } refusal)
            return refusal;
        var details = ExchangePayJson.ParsePromptDetails(prompt!.Details);
        if (details.HasSelection && details.NetworkId == networkId && await IsHeldAsync(details, cancellationToken))
            return new SelectNetworkResult(SelectNetworkStatus.Unchanged, null, details);

        if (throttle is not null && !await throttle())
            return new SelectNetworkResult(SelectNetworkStatus.Throttled, new PayerText(TooManyRequestsText), null);

        using var invoiceLock = await _invoiceLocks.AcquireAsync(invoiceId, cancellationToken);
        invoice = await invoices.GetInvoice(invoiceId);
        if (Check(invoice, pmi, out prompt) is { } refusalNow)
            return refusalNow;
        details = ExchangePayJson.ParsePromptDetails(prompt!.Details);
        if (details.HasSelection && details.NetworkId == networkId && await IsHeldAsync(details, cancellationToken))
            return new SelectNetworkResult(SelectNetworkStatus.Unchanged, null, details);

        var store = await stores.FindStore(invoice!.StoreId);
        // The method's configuration is kept when the method is merely hidden; without one it was removed.
        if (store?.GetPaymentMethodConfig(pmi) is not { } configToken)
            return Rejected(new PayerText("{0} is not available for this invoice any more.", asset.Code));
        ExchangePayAssetConfig config;
        try
        {
            config = ExchangePayAssetConfig.Parse(configToken);
        }
        catch (FormatException)
        {
            return Rejected(new PayerText("{0} is not available for this invoice any more.", asset.Code));
        }
        var networks = await ListNetworksAsync(invoice.StoreId, asset.Code, config, cancellationToken);
        if (networks.All(n => n.Id != networkId))
            return new SelectNetworkResult(SelectNetworkStatus.Unavailable,
                new ReserveResult(ReserveOutcome.NetworkUnavailable, null, null, null).ForPayer(asset.Code), null);

        var settings = await storeSettings.GetAsync(invoice.StoreId, cancellationToken);
        var assetName = await AssetNameAsync(invoice.StoreId, asset, cancellationToken);
        var result = await ReserveAsync(invoice, prompt, asset, networkId, config, settings, networks, assetName, false, cancellationToken);
        if (!result.Ok)
        {
            var status = result.Outcome is ReserveOutcome.Busy or ReserveOutcome.NetworkUnavailable
                ? SelectNetworkStatus.Unavailable
                : SelectNetworkStatus.Rejected;
            return new SelectNetworkResult(status, result.ForPayer(asset.Code), null);
        }

        await SaveAsync(invoice.Id, prompt);
        await AddSearchTermAsync(invoice.Id, prompt.Destination);
        return new SelectNetworkResult(SelectNetworkStatus.Selected, null, ExchangePayJson.ParsePromptDetails(prompt.Details));
    }

    /// <summary>
    /// Exact-amount mode: after a payment that leaves the invoice unpaid, the amount the payer is asked for
    /// has changed. The old claim is given back and a new one is taken for the amount still due.
    /// </summary>
    public async Task RenewExactAmountClaimsAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        using var invoiceLock = await _invoiceLocks.AcquireAsync(invoiceId, cancellationToken);
        var invoice = await invoices.GetInvoice(invoiceId);
        if (invoice is null || invoice.Status != InvoiceStatus.New || invoice.ExpirationTime <= time.GetUtcNow())
            return;
        // Paid within the store's tolerance: BTCPay is about to mark the invoice paid, nothing more is asked for.
        if (!invoice.IsUnderPaid)
            return;
        foreach (var prompt in invoice.GetPaymentPrompts().Where(p => p.Activated))
        {
            if (!assets.TryGetAsset(prompt.PaymentMethodId, out var asset))
                continue;
            var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
            if (!details.HasSelection || details.Mode != MatchMode.ExactAmount || details.ReservationId is null)
                continue;
            var due = AmountForSlot(prompt, asset, details.AmountSlot);
            if (due <= 0m || due == details.ExpectedAmount)
                continue;

            var networkId = details.NetworkId!;
            // The payer goes on with the names the prompt already showed.
            var networks = details.Networks;
            var assetName = details.AssetName;
            await reservations.ReleaseAsync(details.ReservationId, cancellationToken);
            var store = await stores.FindStore(invoice.StoreId);
            ExchangePayAssetConfig? config = null;
            try
            {
                config = store?.GetPaymentMethodConfig(prompt.PaymentMethodId) is { } token ? ExchangePayAssetConfig.Parse(token) : null;
            }
            catch (FormatException)
            {
                // Handled below: without a readable configuration nothing new is reserved.
            }
            var settings = await storeSettings.GetAsync(invoice.StoreId, cancellationToken);
            ReserveResult? result = null;
            if (config is not null && settings.Mode == MatchMode.ExactAmount)
            {
                try
                {
                    result = await ReserveAsync(invoice, prompt, asset, networkId, config, settings, networks, assetName, true, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Invoice {InvoiceId}: the claim for the amount still due could not be taken", invoiceId);
                }
            }
            if (result is not { Ok: true })
            {
                // Showing the old amount would ask the payer for money nothing is waiting for.
                ApplyNoSelection(prompt, asset, settings.Mode, networks, assetName);
                await WriteLogAsync(invoiceId,
                    $"{prompt.PaymentMethodId}: a payment left the invoice partly paid and no account was free for the amount still due. The payer has to pick the network again.",
                    true);
            }
            else
            {
                await WriteLogAsync(invoiceId,
                    $"{prompt.PaymentMethodId}: partly paid. The payer is now asked for {result.Reservation!.ExpectedAmount} {asset.Code}.", false);
            }
            await SaveAsync(invoiceId, prompt);
        }
    }

    private async Task SaveAsync(string invoiceId, PaymentPrompt prompt)
    {
        await invoices.UpdatePrompt(invoiceId, prompt);
        events.Publish(new InvoiceNeedUpdateEvent(invoiceId));
        // The event the open checkout page listens to.
        events.Publish(new InvoiceNewPaymentDetailsEvent(invoiceId, ExchangePayJson.ParsePromptDetails(prompt.Details), prompt.PaymentMethodId));
    }

    /// <summary>Lets the merchant find the invoice by the address it was paid to. A convenience: failing is not an error.</summary>
    private async Task AddSearchTermAsync(string invoiceId, string? address)
    {
        if (string.IsNullOrEmpty(address))
            return;
        try
        {
            await invoices.AddSearchTerms(invoiceId, [address]);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Invoice {InvoiceId}: the address could not be added to the search terms", invoiceId);
        }
    }

    private async Task WriteLogAsync(string invoiceId, string message, bool warning)
    {
        try
        {
            var logs = new InvoiceLogs();
            logs.Write(message, warning ? InvoiceEventData.EventSeverity.Warning : InvoiceEventData.EventSeverity.Info);
            await invoices.AddInvoiceLogs(invoiceId, logs);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invoice {InvoiceId}: a log line could not be written", invoiceId);
        }
    }

    /// <summary>True while the reservation behind the prompt's address still holds its claim.</summary>
    private async Task<bool> IsHeldAsync(ExchangePayPromptDetails details, CancellationToken cancellationToken) =>
        details.ReservationId is { } id && await reservations.GetAsync(id, cancellationToken) is { Active: true } reservation &&
        reservation.NetworkId == details.NetworkId && reservation.Address == details.Address;

    private SelectNetworkResult? Check(InvoiceEntity? invoice, PaymentMethodId pmi, out PaymentPrompt? prompt)
    {
        prompt = invoice?.GetPaymentPrompt(pmi);
        // An archived invoice is not shown to the public either.
        if (invoice is null || prompt is null || invoice.Archived)
            return new SelectNetworkResult(SelectNetworkStatus.NotFound, null, null);
        if (invoice.Status != InvoiceStatus.New || invoice.ExpirationTime <= time.GetUtcNow())
            return Rejected(new PayerText("This invoice can no longer be paid."));
        if (!prompt.Activated)
            return Rejected(new PayerText("This payment method is not active for the invoice."));
        return null;
    }

    private static SelectNetworkResult Rejected(PayerText text) => new(SelectNetworkStatus.Rejected, text, null);
}
