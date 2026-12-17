using System.Globalization;
using System.Text.Json;
using ExchangePay.Core.Internal;

namespace ExchangePay.Core.Tests;

/// <summary>
/// The lenient reading of a number: the fields an exchange leaves empty, fills with a word or sends as
/// <c>false</c> for "none". They are no number, and they are no reason to refuse the whole answer.
/// </summary>
public class JsonNumberTests
{
    private static JsonElement Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("""{"v":"1.50"}""", "1.50")]
    [InlineData("""{"v":1.5}""", "1.5")]
    [InlineData("""{"v":0}""", "0")]
    [InlineData("""{"v":"0"}""", "0")]
    [InlineData("""{"v":"-2"}""", "-2")]
    [InlineData("""{"v":"1e-8"}""", "0.00000001")]
    [InlineData("""{"v":1E3}""", "1000")]
    [InlineData("""{"v":" 7 "}""", "7")]
    [InlineData("""{"v":"0.0000000000000000000000000001"}""", "0.0000000000000000000000000001")]
    public void A_number_is_read_whether_it_came_as_a_number_or_as_a_text(string json, string expected) =>
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), Read(json).Number("v"));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"other":1}""")]
    [InlineData("""{"v":null}""")]
    [InlineData("""{"v":""}""")]
    [InlineData("""{"v":"   "}""")]
    [InlineData("""{"v":"none"}""")]
    [InlineData("""{"v":"NaN"}""")]
    [InlineData("""{"v":false}""")]
    [InlineData("""{"v":true}""")]
    [InlineData("""{"v":[1]}""")]
    [InlineData("""{"v":{"a":1}}""")]
    [InlineData("""{"v":"1,5"}""")]
    [InlineData("""{"v":"1 000"}""")]
    [InlineData("""{"v":"0x10"}""")]
    [InlineData("""{"v":"1e40"}""")]
    [InlineData("""{"v":1e40}""")]
    [InlineData("[1]")]
    [InlineData("\"5\"")]
    [InlineData("5")]
    public void What_is_no_number_is_read_as_none_and_is_no_error(string json) =>
        Assert.Null(Read(json).Number("v"));

    [Fact]
    public void An_answer_that_was_never_there_has_no_number() =>
        Assert.Null(default(JsonElement).Number("v"));

    [Fact]
    public void The_language_of_the_server_does_not_change_what_is_read()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            // In these languages a comma stands where the point does: 1.5 must stay one and a half.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(1.5m, Read("""{"v":"1.5"}""").Number("v"));
            Assert.Null(Read("""{"v":"1,5"}""").Number("v"));
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal(1234.5m, Read("""{"v":"1234.5"}""").Number("v"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void The_strict_reading_refuses_what_the_lenient_one_passes_over()
    {
        // Two readings on purpose: a balance or an amount that cannot be read must stop the answer, a
        // limit that an exchange fills with a word must not.
        var answer = Read("""{"v":"none"}""");
        Assert.Null(answer.Number("v"));
        Assert.Throws<FormatException>(() => answer.Dec("v"));
        Assert.Equal(answer.Dec("w"), answer.Number("w"));
        var number = Read("""{"v":"2.50"}""");
        Assert.Equal(number.Dec("v"), number.Number("v"));
    }
}
