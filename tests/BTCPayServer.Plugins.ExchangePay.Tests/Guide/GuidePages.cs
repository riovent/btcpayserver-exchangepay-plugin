using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using BTCPayServer.Plugins.ExchangePay.Rates;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide;

/// <summary>What one site of an exchange can do, read from a client that is made for the site and never asked anything.</summary>
internal sealed record SiteFacts(ExchangeRegion Region, bool Sells, bool SendsOut, bool PaysPayouts, bool TradingWalletApart, bool Pushes);

/// <summary>
/// The files of the user guide that are made from the code: what each exchange and each of its sites
/// supports, the assets and the networks the plugin knows. Nothing here asks an exchange anything: the
/// facts are the ones the plugin itself goes by.
/// </summary>
internal static class GuidePages
{
    public const string Marker =
        "<!-- Made from the plugin's code by the test class GuideFromCodeTests. Change the code or that class and write the file again: a change made here is lost. -->";

    /// <summary>Every file that is made from the code: its path under docs/guide, with forward slashes, and its text.</summary>
    public static IReadOnlyDictionary<string, string> All()
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["_includes/generated/assets.md"] = Assets(),
            ["_includes/generated/networks.md"] = Networks(),
            ["_includes/generated/exchanges.md"] = Exchanges()
        };
        var order = 1;
        foreach (var descriptor in ExchangeRegistry.All)
            files[$"exchanges/{descriptor.Id}.md"] = Exchange(descriptor, order++);
        return files;
    }

    /// <summary>The sites of an exchange with what each can do.</summary>
    public static IReadOnlyList<SiteFacts> Sites(ExchangeDescriptor descriptor) =>
        descriptor.Regions.Select(region =>
        {
            using var http = new HttpClient(new NoCalls());
            var client = descriptor.CreateClient(http, Options(descriptor, region), TimeProvider.System);
            var feeKnown = descriptor.WithdrawFeeMode is WithdrawFeeMode.OnTop or WithdrawFeeMode.FromAmount;
            return new SiteFacts(region, client.SupportsTrading, client.SupportsWithdrawal, client.SupportsWithdrawal && feeKnown,
                client.HasSeparateTradingWallet, descriptor.CreatePushClient is not null && region.WebSocketBase is not null);
        }).ToList();

    private static string Assets()
    {
        var text = new StringBuilder().AppendLine(Marker).AppendLine();
        text.AppendLine("| Asset | Name | Decimals | Decimals of an exact amount |");
        text.AppendLine("| --- | --- | ---: | ---: |");
        foreach (var asset in AssetCatalog.BuiltIn)
            text.AppendLine(Inv($"| {asset.Code} | {Cell(asset.Name)} | {asset.Decimals} | {asset.ExactDecimals} |"));
        text.AppendLine().AppendLine(Inv($"{AssetCatalog.BuiltIn.Count} assets come with the plugin."));
        return text.ToString();
    }

    private static string Networks()
    {
        var text = new StringBuilder().AppendLine(Marker).AppendLine();
        text.AppendLine("| Network | Also known as | Memo or tag | Block explorer |");
        text.AppendLine("| --- | --- | --- | --- |");
        foreach (var network in NetworkCatalog.All)
        {
            var explorer = network.TxUrl is null ? "" : new Uri(string.Format(CultureInfo.InvariantCulture, network.TxUrl, "0")).Host;
            text.AppendLine(Inv($"| {Cell(network.Name)} | {Cell(network.Label ?? "")} | {(network.HasMemo ? "usually needed" : "")} | {explorer} |"));
        }
        text.AppendLine().AppendLine(Inv($"The plugin knows {NetworkCatalog.All.Count} networks by name."));
        return text.ToString();
    }

    private static string Exchanges()
    {
        var text = new StringBuilder().AppendLine(Marker).AppendLine();
        text.AppendLine("| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts | Gift cards | Gives a rate |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var descriptor in ExchangeRegistry.All)
        foreach (var site in Sites(descriptor))
        {
            var name = descriptor.Regions.Count == 1 ? descriptor.DisplayName : $"{descriptor.DisplayName}: {site.Region.DisplayName}";
            text.AppendLine(
                $"| [{Cell(name)}]({{% link exchanges/{descriptor.Id}.md %}}) | yes | {Told(descriptor, site)} | {YesNo(site.Sells)} | {YesNo(site.SendsOut)} | " +
                $"{YesNo(site.PaysPayouts)} | {YesNo(descriptor.GiftCards is not null)} | {YesNo(descriptor.Tickers is not null)} |");
        }
        return text.ToString();
    }

    private static string Exchange(ExchangeDescriptor descriptor, int order)
    {
        var name = descriptor.DisplayName;
        var sites = Sites(descriptor);
        var text = new StringBuilder();
        text.AppendLine("---").AppendLine($"title: {name}").AppendLine("parent: Exchanges").AppendLine(Inv($"nav_order: {order}")).AppendLine("---").AppendLine();
        text.AppendLine(Marker).AppendLine();
        text.AppendLine($"# {name}").AppendLine("{: .no_toc }").AppendLine().AppendLine("1. TOC").AppendLine("{:toc}").AppendLine();

        text.AppendLine("## Sites and what each can do").AppendLine();
        if (sites.Count > 1)
        {
            text.AppendLine(Inv($"{name} runs {sites.Count} sites. A key only works on the site it was made on: choose that site as \"Region\" on the account form."));
            text.AppendLine();
        }
        text.AppendLine("| Site | Takes payments | Reports deposits by itself | Sells | Sends funds out | Pays payouts |");
        text.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var site in sites)
            text.AppendLine($"| {Cell(site.Region.DisplayName)} | yes | {Told(descriptor, site)} | {YesNo(site.Sells)} | {YesNo(site.SendsOut)} | {YesNo(site.PaysPayouts)} |");
        text.AppendLine();

        text.AppendLine("## The key").AppendLine();
        text.AppendLine(descriptor.RequiresPassphrase
            ? $"A key of {name} comes with a passphrase, and the account form asks for it besides the key and the secret."
            : $"A key of {name} has no passphrase: the account form asks for the key and the secret.");
        if (descriptor.WantsCountry)
            text.AppendLine().AppendLine($"The account form also has the field \"Country of the account holder\". It is optional: {name} asks for the country with some requests, and without one the account trades only on the markets every account of {name} may trade on.");
        text.AppendLine();
        List(text, "For taking payments:", descriptor.KeyHints);
        List(text, "For selling what was received:", descriptor.SellingKeyHints);
        List(text, "For selling and for sending funds out:", descriptor.SettlementKeyHints);
        text.AppendLine("The account form shows these lines where they apply. They were written from the exchange's documentation, and an exchange may have changed a name since.").AppendLine();

        text.AppendLine("## How a payment is found").AppendLine();
        if (descriptor.Webhook is { } webhook)
        {
            text.AppendLine($"{name} can call a web address of your server when a deposit arrives. The plugin shows that address when the account is saved.").AppendLine();
            List(text, "To switch it on:", webhook.SetupHints);
        }
        if (descriptor.CreatePushClient is not null)
        {
            var where = sites.All(site => site.Pushes) ? "" : " on " + Join(sites.Where(site => site.Pushes).Select(site => site.Region.DisplayName));
            text.AppendLine(descriptor.Push == PushSupport.Record
                ? $"{name} reports a deposit by itself{where}: the plugin keeps a connection open and is told the deposit when it arrives."
                : $"{name} reports by itself that an account's balance changed{where}: the plugin keeps a connection open and reads the deposits at once when it is told.");
            if (sites.Any(site => !site.Pushes))
                text.AppendLine().AppendLine($"On {Join(sites.Where(site => !site.Pushes).Select(site => site.Region.DisplayName))} there is no such connection, and the account is read on a timer.");
            text.AppendLine().AppendLine("While the connection works, the account is still read from time to time as a check.");
        }
        else if (descriptor.Webhook is null)
            text.AppendLine($"{name} does not report deposits by itself, so the account is read on a timer while an invoice waits.");
        text.AppendLine().AppendLine(Inv($"{name} is never read more often than every {(int)descriptor.MinPollInterval.TotalSeconds} seconds, whatever the settings say."));
        text.AppendLine().AppendLine(descriptor.NetworkKnownForEveryDeposit
            ? $"{name} says on which network every deposit arrived. So with \"What one invoice holds\" set to \"The asset on one network\", two invoices can wait on one account for the same asset on different networks."
            : $"{name} does not say on which network every deposit arrived, so an invoice holds the asset on every network there, whatever \"What one invoice holds\" is set to.");
        text.AppendLine();

        text.AppendLine("## Selling").AppendLine();
        if (!sites.Any(site => site.Sells))
            text.AppendLine($"The plugin does not sell at {name}.");
        else
        {
            text.AppendLine(sites.All(site => site.Sells)
                ? $"An account at {name} can sell what it received, once \"This account may sell\" is switched on for it."
                : $"An account on {Join(sites.Where(site => site.Sells).Select(site => site.Region.DisplayName))} can sell what it received, once \"This account may sell\" is switched on for it. On {Join(sites.Where(site => !site.Sells).Select(site => site.Region.DisplayName))} the plugin does not sell.");
            if (sites.Any(site => site.Sells && site.TradingWalletApart))
                text.AppendLine().AppendLine($"{name} keeps what is traded apart from what is deposited: for a sale the plugin moves the coin to the trading wallet, sells it there and moves what it got back.");
            if (descriptor.SecondFactorMayBeAsked)
                text.AppendLine().AppendLine($"{name} may ask the holder of an account for a second factor before it carries out a sale that was ordered through its API. Where it does, every sale waits for you.");
        }
        text.AppendLine();

        text.AppendLine("## Sending funds out and payouts").AppendLine();
        if (!sites.Any(site => site.SendsOut))
            text.AppendLine($"The plugin sends nothing out of an account at {name}: such an account takes payments, and what it took stays on it.");
        else
        {
            text.AppendLine(sites.All(site => site.SendsOut)
                ? $"An account at {name} can send what it took to a main account, once \"This account may withdraw\" is switched on for it."
                : $"An account on {Join(sites.Where(site => site.SendsOut).Select(site => site.Region.DisplayName))} can send what it took to a main account, once \"This account may withdraw\" is switched on for it. On {Join(sites.Where(site => !site.SendsOut).Select(site => site.Region.DisplayName))} the plugin sends nothing out.");
            text.AppendLine().AppendLine(descriptor.WithdrawFeeMode switch
            {
                WithdrawFeeMode.OnTop => $"{name} charges its withdrawal fee on top: the amount that was asked for arrives, and the amount and the fee leave the account. Because this is known, an account there can also pay payouts, once \"This account may pay payouts\" is switched on for it.",
                WithdrawFeeMode.FromAmount => $"{name} takes its withdrawal fee out of the amount: the amount that was asked for leaves the account, and the amount less the fee arrives. Because this is known, an account there can also pay payouts, once \"This account may pay payouts\" is switched on for it.",
                _ => $"How {name} takes its withdrawal fee is not known to the plugin yet. So an account there pays no payouts: the plugin does not guess with a recipient's money."
            });
        }
        text.AppendLine();

        if (descriptor.CatalogueAssets is { } covered)
        {
            text.AppendLine("## Assets").AppendLine();
            text.AppendLine($"{name} describes the networks of one asset at a time. So the plugin reads them for the assets a store accepts and for these: {string.Join(", ", covered)}.").AppendLine();
        }

        text.AppendLine("## Gift cards").AppendLine();
        if (descriptor.GiftCards is not { } cards)
            text.AppendLine($"{name} gives the plugin no way to redeem a prepaid code, so an account there takes no gift cards.");
        else
        {
            text.AppendLine($"An account at {name} that receives payments can take a {cards.ProductName} as payment, once \"Payers may pay invoices with a {cards.ProductName}\" is switched on for it. The switch is off until you switch it on. The payer types the card's \"{cards.CodeLabel}\"{(cards.NumberLabel is null ? "" : $" and its \"{cards.NumberLabel}\"")} at the checkout.").AppendLine();
            text.AppendLine(cards.NumberLabel is null
                ? "- What a code holds is known only once it was redeemed."
                : $"- By the \"{cards.NumberLabel}\" the plugin reads what a card holds before anything is redeemed.");
            if (cards.TakesPassphrase)
                text.AppendLine("- Whoever made a code can have put a passphrase on it. The payer then types it with the code.");
            text.AppendLine(cards.ListsRedemptions
                ? "- When the exchange's answer to a code is lost, the plugin asks the exchange's list of redeemed codes about it. For that the code is kept encrypted on your server until the outcome is known."
                : cards.NumberLabel is not null
                    ? "- When the exchange's answer to a code is lost, the plugin reads the card by its number again. A card that can still be redeemed was not redeemed. One that cannot was redeemed by someone, and the exchange does not say by which account: the entry then waits for you on the page \"Gift cards\". The code itself is not kept."
                    : "- When the exchange's answer to a code is lost, the exchange offers no way to look it up: the entry waits for you on the page \"Gift cards\". The code itself is not kept.");
            text.AppendLine(cards.CreditedWithDeposits
                ? "- What a redeemed code holds is credited where deposits are credited, so it is counted and moved on together with them."
                : "- The exchange does not document that a redeemed code is credited where deposits are credited, so what it holds is counted for the invoice and is not moved on by settlement.");
            if (cards.WrongCodes is { } codes)
                text.AppendLine(Inv($"- After {codes.WrongEntries} wrong codes within {Span(codes.Within)} the exchange stops redeeming for the account."));
            if (cards.WrongNumbers is { } numbers)
                text.AppendLine(Inv($"- After {numbers.WrongEntries} wrong numbers within {Span(numbers.Within)} the exchange stops reading cards for the account."));
            text.AppendLine();
            List(text, "Before you take these as payment:", cards.MerchantNotes);
            List(text, "What the key and the account need for it:", cards.KeyHints);
        }
        text.AppendLine();

        text.AppendLine("## Rates").AppendLine();
        text.AppendLine(descriptor.Tickers is not null
            ? $"The plugin adds the rate source `{ExchangePayRates.SourceId(descriptor.Id)}`, which reads {name}'s public price list. No API key is used for that. Its prices also go into the source `{ExchangePayRates.CombinedId}`, the median of the exchanges that list a market."
            : $"The plugin reads no prices from {name}: there is no rate source for it.");
        return text.ToString().Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
    }

    private static void List(StringBuilder text, string lead, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return;
        text.AppendLine(lead).AppendLine();
        foreach (var line in lines)
            text.AppendLine("- " + line.Replace("|", "\\|", StringComparison.Ordinal));
        text.AppendLine();
    }

    private static string Told(ExchangeDescriptor descriptor, SiteFacts site) =>
        site.Pushes ? descriptor.Push == PushSupport.Record ? "yes" : "yes, as a change of the balance"
        : descriptor.Webhook is not null ? "yes, by calling your server"
        : "no";

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Cell(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);

    private static string Join(IEnumerable<string> names)
    {
        var all = names.ToList();
        return all.Count <= 1 ? string.Concat(all) : string.Join(", ", all.Take(all.Count - 1)) + " and " + all[^1];
    }

    private static string Span(TimeSpan time) =>
        time.TotalHours >= 1 && time.TotalHours % 1 == 0 ? Inv($"{(int)time.TotalHours} hour{(time.TotalHours == 1 ? "" : "s")}")
        : Inv($"{(int)time.TotalMinutes} minutes");

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>A key in the form each exchange's client takes, made up on the spot: it signs nothing, because nothing is sent.</summary>
    private static ExchangeConnectionOptions Options(ExchangeDescriptor descriptor, ExchangeRegion region)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var secret = descriptor.Kind == ExchangeKind.Coinbase ? key.ExportECPrivateKeyPem() : Convert.ToBase64String(new byte[32]);
        var name = descriptor.Kind == ExchangeKind.Coinbase ? "organizations/guide/apiKeys/guide" : "guide";
        return new ExchangeConnectionOptions
        {
            Exchange = descriptor.Kind,
            Region = region.Id,
            Credentials = new ExchangeCredentials(name, secret, descriptor.RequiresPassphrase ? "guide" : null)
        };
    }

    private sealed class NoCalls : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The guide is made without a call to an exchange.");
    }
}
