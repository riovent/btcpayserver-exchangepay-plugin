using System.Globalization;

namespace ExchangePay.Core.Tests;

/// <summary>How a number is written where its form matters: in a request, in a stored setting, on a page.</summary>
public class DigitsTests
{
    [Theory]
    [InlineData("0", "0")]
    [InlineData("0.0", "0")]
    [InlineData("0.9000", "0.9")]
    [InlineData("12.50", "12.5")]
    [InlineData("1000", "1000")]
    [InlineData("1000.000", "1000")]
    [InlineData("-3.1400", "-3.14")]
    [InlineData("0.00000001", "0.00000001")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    [InlineData("0.1000000000000000000000000000", "0.1")]
    [InlineData("123456789.123456789", "123456789.123456789")]
    [InlineData("1234567.891", "1234567.891")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335", "-79228162514264337593543950335")]
    [InlineData("7.9228162514264337593543950335", "7.9228162514264337593543950335")]
    public void A_number_is_written_in_plain_digits_without_trailing_zeros(string given, string written)
    {
        var value = decimal.Parse(given, CultureInfo.InvariantCulture);
        Assert.Equal(written, Digits.Plain(value));
        // The text says the same value again: nothing was rounded and nothing was cut.
        Assert.Equal(value, decimal.Parse(Digits.Plain(value), CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    [InlineData("hi-IN")]
    [InlineData("fa-IR")]
    [InlineData("en-US")]
    public void The_language_of_the_server_changes_no_digit(string language)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(language);
            Assert.Equal("1234567.891", Digits.Plain(1234567.891m));
            Assert.Equal("-0.5", Digits.Plain(-0.50m));
            Assert.Equal("0.00000001", Digits.Plain(0.00000001m));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_number_is_never_written_with_an_exponent_a_grouping_sign_or_a_space()
    {
        decimal[] values = [decimal.MaxValue, decimal.MinValue, 0.0000000000000000000000000001m, 1e-20m, 1e20m, 1_000_000m, 0.000001m, 1m / 3m];
        foreach (var value in values)
            Assert.Matches("^-?(0|[1-9][0-9]*)(\\.[0-9]*[1-9])?$", Digits.Plain(value));
    }

    [Fact]
    public void A_zero_with_a_sign_is_written_as_zero()
    {
        // A product of zero and a negative number carries a sign that says nothing.
        Assert.Equal("0", Digits.Plain(0m * -1m));
        Assert.Equal("0", Digits.Plain(decimal.Negate(0.000m)));
    }

    [Fact]
    public void Two_ways_to_write_one_value_come_out_as_one_text()
    {
        // 0.9000 and 0.9 are equal as numbers. A strict count of the decimals must not tell them apart.
        Assert.Equal(Digits.Plain(0.9m), Digits.Plain(0.9000m));
        Assert.Equal(Digits.Plain(5m), Digits.Plain(5.0000000000000000000000000000m));
    }
}
