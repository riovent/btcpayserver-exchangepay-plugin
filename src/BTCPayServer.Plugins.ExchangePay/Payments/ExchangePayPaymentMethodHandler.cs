using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Reservations;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>The payment method of one asset: "pay with this asset to one of the merchant's exchange accounts".</summary>
public sealed class ExchangePayPaymentMethodHandler(
    AssetDefinition asset,
    StoreSettingsService storeSettings,
    ExchangePayPromptService prompts,
    RemovalState removal,
    ILogger<ExchangePayPaymentMethodHandler> logger) : IPaymentMethodHandler
{
    public AssetDefinition Asset => asset;
    public PaymentMethodId PaymentMethodId { get; } = ExchangePayAssets.GetPaymentMethodId(asset.Code);
    public JsonSerializer Serializer => ExchangePayJson.Serializer;

    public async Task BeforeFetchingRates(PaymentMethodContext context)
    {
        var prompt = context.Prompt;
        // While the plugin's data is being removed the prompt gets no currency and stays active: BTCPay
        // then fetches no rate for it and asks ConfigurePrompt at once, which refuses, so that the
        // invoice is made without this payment method.
        if (removal.Begun)
            return;
        // The currency comes first and without condition: BTCPay fetches the rate of every prompt that has
        // one right after this call, once, and keeps it for the life of the invoice.
        prompt.Currency = asset.Code;
        prompt.Divisibility = asset.Decimals;
        try
        {
            var settings = await storeSettings.GetAsync(context.Store.Id);
            prompt.Divisibility = ExchangePayPromptService.DivisibilityFor(asset, settings.Mode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // BTCPay runs this for every payment method of the store at once, and an exception here fails
            // the whole invoice, for every payment method. The decimals are set again, from the settings,
            // when the prompt is configured; if the settings still can't be read then, only this method fails.
            logger.LogWarning(ex, "Store {StoreId}: the ExchangePay settings could not be read while an invoice was created", context.Store.Id);
        }
        prompt.RateDivisibility = null;
        // A deposit to an exchange costs the merchant nothing, so there is never a network fee.
        prompt.PaymentMethodFee = 0m;
        prompt.TweakFee = 0m;

        // While the invoice is being created it has no prompts yet. The prompt is made inactive then,
        // whatever the store's lazy setting says: the payer has not picked a network, and no account may be
        // set aside for an asset the payer never looks at. The rate is still fetched and fixed with the
        // invoice, because the currency is set above. When BTCPay activates the prompt later the invoice
        // has the prompt, and the fresh one stays active.
        if (context.InvoiceEntity.GetPaymentPrompt(PaymentMethodId) is null)
            prompt.Inactive = true;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var invoice = context.InvoiceEntity;
        var prompt = context.Prompt;
        // Held to the end: the removal waits for a prompt that is being made before it takes the tables away.
        using var turn = removal.Enter()
            ?? throw new PaymentMethodUnavailableException($"{asset.Code} can't be paid this way any more. Please pick another payment method.");
        var settings = await storeSettings.GetAsync(context.Store.Id);
        if (settings.Mode == MatchMode.ExactAmount && (invoice.Price <= 0m || invoice.IsUnsetTopUp()))
            throw new PaymentMethodUnavailableException(new ReserveResult(ReserveOutcome.AmountRequired, null, null, null).PayerMessage(asset.Code));

        ExchangePayAssetConfig config;
        try
        {
            config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        }
        catch (FormatException)
        {
            throw new PaymentMethodUnavailableException($"The store's {asset.Code} settings can't be read.");
        }
        var networks = await prompts.ListNetworksAsync(context.Store.Id, asset.Code, config);
        if (networks.Count == 0)
            throw new PaymentMethodUnavailableException($"No exchange account takes {asset.Code} right now. Please pick another payment method.");

        var assetName = await prompts.AssetNameAsync(context.Store.Id, asset);
        ExchangePayPromptService.ApplyNoSelection(prompt, asset, settings.Mode, networks, assetName);
        ExchangePayPromptService.OfferGiftCards(prompt, await prompts.GiftCardsAsync(context.Store.Id));
        if (networks.Count != 1)
            return;

        // Nothing to choose: take the only network at once.
        var result = await prompts.ReserveAsync(invoice, prompt, asset, networks[0].Id, config, settings, networks, assetName, false);
        if (!result.Ok)
            throw new PaymentMethodUnavailableException(result.PayerMessage(asset.Code));
        // Lets the merchant find the invoice by the address it was paid to.
        if (!string.IsNullOrEmpty(prompt.Destination))
            context.AdditionalSearchTerms.Add(prompt.Destination);
    }

    /// <summary>Account data is for the store's owner only.</summary>
    public void StripDetailsForNonOwner(object details)
    {
        if (details is not ExchangePayPromptDetails prompt)
            return;
        prompt.Exchange = null;
        prompt.AccountId = null;
        prompt.AccountLabel = null;
        prompt.ReservationId = null;
        // What the checkout offers is no secret to a payer; whoever reads the invoice through the API
        // without the right to see the store's accounts is told nothing about the exchanges it uses.
        prompt.GiftCards = null;
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);
    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);
    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);

    public ExchangePayAssetConfig ParsePaymentMethodConfig(JToken? config) => ExchangePayAssetConfig.Parse(config);

    public ExchangePayPromptDetails ParsePaymentPromptDetails(JToken? details) => ExchangePayJson.ParsePromptDetails(details);

    public ExchangePayPaymentDetails ParsePaymentDetails(JToken? details) => ExchangePayJson.ParsePaymentDetails(details);

    public Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        try
        {
            // Written back in its canonical form: known ids only, no duplicates.
            validationContext.Config = ParsePaymentMethodConfig(validationContext.Config).ToJson();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            validationContext.ModelState.AddModelError(nameof(validationContext.Config), ex.Message);
        }
        return Task.CompletedTask;
    }
}
