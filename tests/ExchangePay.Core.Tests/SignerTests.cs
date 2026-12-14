namespace ExchangePay.Core.Tests;

public class SignerTests
{
    [Fact]
    public void Binance_matches_published_example()
    {
        // Example from Binance's REST API docs (request security section).
        var signature = RequestSigner.Binance(
            "NhqPtmdSJYdKjVHjA7PZj4Mge3R5YNiP1e3UZjInClVN65XAbvqqM6A7H5fATj0j",
            "symbol=LTCBTC&side=BUY&type=LIMIT&timeInForce=GTC&quantity=1&price=0.1&recvWindow=5000&timestamp=1499827319559");
        Assert.Equal("c8db56825ae71d6d79447849e617115f4a920fa2acdcab2b053c4b2838bd6b71", signature);
    }

    [Fact]
    public void Binance_signs_query_then_body()
    {
        Assert.Equal(RequestSigner.Binance("s", "a=1&b=2"), RequestSigner.Binance("s", "a=1", "&b=2"));
    }

    [Fact]
    public void Okx_timestamp_has_milliseconds_and_z()
    {
        var ts = RequestSigner.OkxTimestamp(new DateTimeOffset(2020, 12, 8, 9, 8, 57, 715, TimeSpan.Zero));
        Assert.Equal("2020-12-08T09:08:57.715Z", ts);
    }

    [Fact]
    public void Query_builder_encodes_and_skips_nulls()
    {
        var q = RequestSigner.BuildQuery([new("a", "x y"), new("b", null), new("c", "1&2")]);
        Assert.Equal("a=x%20y&c=1%262", q);
    }
}
