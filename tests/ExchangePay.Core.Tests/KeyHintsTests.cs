using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

public class KeyHintsTests
{
    // The account page shows KeyHints to a merchant whose account only receives payments. A hint that
    // speaks of selling, converting or sending funds on would describe something that page cannot do,
    // and would lead to a key with rights nothing uses. Such hints belong in SettlementKeyHints.
    private static readonly string[] WordsOfLaterUses = ["sweep", "convert", "sell", "sold"];

    [Fact]
    public void No_hint_for_receiving_speaks_of_selling_or_sending_funds_on()
    {
        Assert.All(ExchangeRegistry.All, d =>
        {
            Assert.NotEmpty(d.KeyHints);
            Assert.All(d.KeyHints, hint =>
                Assert.DoesNotContain(WordsOfLaterUses, word => hint.Contains(word, StringComparison.OrdinalIgnoreCase)));
        });
    }

    [Fact]
    public void Every_exchange_says_what_selling_and_sending_funds_on_need()
    {
        Assert.All(ExchangeRegistry.All, d => Assert.NotEmpty(d.SettlementKeyHints));
    }

    [Fact]
    public void Bitstamp_says_on_the_account_page_that_it_is_experimental()
    {
        // The README and the plugin's description say it, so the page a merchant adds the account on
        // has to say it too.
        Assert.Contains(ExchangeRegistry.Get(ExchangeKind.Bitstamp).KeyHints,
            hint => hint.Contains("experimental", StringComparison.Ordinal));
    }
}
