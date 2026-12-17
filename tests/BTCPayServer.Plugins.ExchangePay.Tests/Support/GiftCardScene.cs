using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>What the tests of gift cards share: an account that takes cards, an entry, and the rows an entry leaves.</summary>
public static class GiftCardScene
{
    /// <summary>The exchange whose cards are read by a number before they are redeemed, and that lists no redemptions.</summary>
    public const string ReadFirst = "binance";
    /// <summary>The exchange that redeems a code unseen, takes a passphrase with it, and lists what it redeemed.</summary>
    public const string Listed = "whitebit";

    public static GiftCardPayments Cards(TestHost host) => host.Get<GiftCardPayments>();

    /// <summary>A receiving account of the store at the exchange, with gift cards switched on.</summary>
    public static async Task<TestAccount> AccountAsync(TestHost host, string storeId, string exchange)
    {
        var account = await host.AddAccountAsync(storeId, exchange);
        var result = await host.Accounts.UpdateAsync(storeId, account.Id, new AccountUpdate { TakeGiftCards = true });
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        return account with { View = result.Account! };
    }

    public static GiftCardEntry Entry(string invoiceId, string exchange, string code, string? number = null, string? passphrase = null,
        string? confirmAsset = null, decimal? confirmAmount = null) => new()
    {
        InvoiceId = invoiceId,
        Exchange = exchange,
        Code = code,
        Number = number,
        Passphrase = passphrase,
        ConfirmAsset = confirmAsset,
        ConfirmAmount = confirmAmount
    };

    /// <summary>
    /// An entry whose answer never arrives. With <paramref name="redeemed"/> the exchange redeemed the
    /// card before the answer was lost; without, the request never reached it.
    /// </summary>
    public static async Task<FakeGiftCard> LoseAnswerAsync(TestHost host, TestAccount account, string exchange, bool redeemed, string invoiceId,
        string code, string number, decimal amount = 25m)
    {
        var desk = account.Exchange.GiftCards;
        var card = desk.Add(code, "USDT", amount, number: number);
        var lost = new HttpRequestException("The connection was reset.");
        if (redeemed)
            desk.AnswerLost = lost;
        else
            desk.RedeemError = lost;
        var answer = await Cards(host).EnterAsync(Entry(invoiceId, exchange, code, number, confirmAsset: "USDT", confirmAmount: amount));
        Assert.Equal(GiftCardOutcome.Unknown, answer.Outcome);
        desk.AnswerLost = null;
        desk.RedeemError = null;
        return card;
    }

    /// <summary>The entries that were written down, in the order they were made.</summary>
    public static async Task<List<GiftCardRedemptionData>> RowsAsync(TestHost host)
    {
        await using var db = host.Database.CreateContext();
        return await db.GiftCardRedemptions.AsNoTracking().OrderBy(g => g.CreatedAt).ThenBy(g => g.Id).ToListAsync();
    }

    public static async Task<GiftCardRedemptionData> RowAsync(TestHost host) => Assert.Single(await RowsAsync(host));

    /// <summary>The words and what fills their places, as one sentence in English.</summary>
    public static string Said(GiftCardAnswer answer) => answer.Text.ToString();
}
