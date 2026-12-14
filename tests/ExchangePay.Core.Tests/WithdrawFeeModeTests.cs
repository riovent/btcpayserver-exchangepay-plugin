using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

public class WithdrawFeeModeTests
{
    // The fee mode decides which amount a withdrawal asks for, so a wrong one loses the fee for the
    // merchant or for the recipient. Every exchange's value is written out here: changing one, or giving
    // one to an exchange that has none, has to be done here too and cannot happen by the way.
    [Theory]
    [InlineData(ExchangeKind.Binance, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.Okx, WithdrawFeeMode.OnTop)]
    [InlineData(ExchangeKind.Bybit, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.KuCoin, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.Bitget, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.Gate, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.Kraken, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.Coinbase, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.CryptoCom, WithdrawFeeMode.Unknown)]
    [InlineData(ExchangeKind.WhiteBit, WithdrawFeeMode.FromAmount)]
    [InlineData(ExchangeKind.Bitstamp, WithdrawFeeMode.Unknown)]
    public void Each_exchange_has_the_fee_mode_written_here(ExchangeKind exchange, WithdrawFeeMode mode)
    {
        Assert.Equal(mode, ExchangeRegistry.Get(exchange).WithdrawFeeMode);
    }

    [Fact]
    public void Only_OKX_and_WhiteBIT_have_a_known_fee_mode()
    {
        // Read from the registry, not from the table above, so that an exchange added later is counted
        // too: it starts as Unknown or fails here.
        var known = ExchangeRegistry.All
            .Where(d => d.WithdrawFeeMode != WithdrawFeeMode.Unknown)
            .Select(d => d.Kind)
            .Order()
            .ToArray();

        Assert.Equal(new[] { ExchangeKind.Okx, ExchangeKind.WhiteBit }, known);
        // The table above has one row for each of these.
        Assert.Equal(11, ExchangeRegistry.All.Count);
        Assert.Equal(11, Enum.GetValues<ExchangeKind>().Length);
    }

    [Fact]
    public void An_exchange_that_sets_no_fee_mode_has_an_unknown_one()
    {
        // Unknown has to be the value a descriptor gets without asking for it; the two others are only
        // ever set on purpose.
        Assert.Equal(WithdrawFeeMode.Unknown, default(WithdrawFeeMode));
        Assert.Equal(
            new[] { WithdrawFeeMode.Unknown, WithdrawFeeMode.OnTop, WithdrawFeeMode.FromAmount },
            Enum.GetValues<WithdrawFeeMode>());
    }
}
