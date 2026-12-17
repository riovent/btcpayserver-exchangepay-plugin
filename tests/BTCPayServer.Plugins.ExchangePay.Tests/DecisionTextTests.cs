using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a person types with a decision is held to a bound before it is kept or sent to an exchange: a
/// form's own bound on a field is no bound for who posts the form by hand.
/// </summary>
public sealed class DecisionTextTests
{
    [Fact]
    public void A_note_is_kept_without_the_space_around_it_and_cut_where_it_is_longer_than_a_decision_keeps()
    {
        Assert.Equal("", DecisionText.Note(null));
        Assert.Equal("", DecisionText.Note("   "));
        Assert.Equal("stocktaking", DecisionText.Note("  stocktaking \n"));

        var full = new string('n', DecisionText.NoteLength);
        Assert.Equal(full, DecisionText.Note(full));
        Assert.Equal(full, DecisionText.Note(full + "more"));
        // The space around a note does not count toward its length.
        Assert.Equal(full, DecisionText.Note("  " + full + "  "));
        // A megabyte posted by hand is a note of the same length as any other.
        Assert.Equal(DecisionText.NoteLength, DecisionText.Note(new string('x', 1_000_000)).Length);
    }

    [Fact]
    public void A_note_is_not_cut_between_the_two_halves_of_one_character_and_does_not_end_in_a_space()
    {
        // The character that would be cut in two is left out whole.
        var halved = new string('n', DecisionText.NoteLength - 1) + "\U0001F600" + "more";
        Assert.Equal(new string('n', DecisionText.NoteLength - 1), DecisionText.Note(halved));
        // One that ends where the note may end is kept.
        var whole = new string('n', DecisionText.NoteLength - 2) + "\U0001F600" + "more";
        Assert.Equal(new string('n', DecisionText.NoteLength - 2) + "\U0001F600", DecisionText.Note(whole));

        var spaced = new string('n', DecisionText.NoteLength - 3) + "   more";
        Assert.Equal(new string('n', DecisionText.NoteLength - 3), DecisionText.Note(spaced));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \t ")]
    public void An_id_that_was_not_given_is_asked_for(string? given)
    {
        Assert.Equal(DecisionText.NoIdText, DecisionText.WhyNotId(given, out var id));
        Assert.Equal("", id);
    }

    [Theory]
    [InlineData("wd-777", "wd-777")]
    [InlineData("  4070000000000012345 \n", "4070000000000012345")]
    [InlineData("A-z_0:9.#/+=~!@$%^&*()[]{}|;',<>?`\"\\", "A-z_0:9.#/+=~!@$%^&*()[]{}|;',<>?`\"\\")]
    public void An_id_of_plain_characters_is_taken_without_the_space_around_it(string given, string taken)
    {
        Assert.Null(DecisionText.WhyNotId(given, out var id));
        Assert.Equal(taken, id);
    }

    [Theory]
    [InlineData("wd 777")]
    [InlineData("wd\t777")]
    [InlineData("wd\n777")]
    [InlineData("wd\0777")]
    [InlineData("wd-777\u007f")]
    [InlineData("wd-777\u00e9")]
    [InlineData("wd-777\u200b")]
    [InlineData("\u0661\u0662\u0663")]
    public void An_id_with_a_space_or_a_character_that_is_not_plain_is_refused(string given) =>
        Assert.Equal(DecisionText.IdText, DecisionText.WhyNotId(given, out _));

    [Fact]
    public void An_id_is_as_long_as_the_longest_an_exchange_is_asked_by_and_no_longer()
    {
        Assert.Null(DecisionText.WhyNotId(new string('7', DecisionText.IdLength), out var id));
        Assert.Equal(DecisionText.IdLength, id.Length);
        Assert.Equal(DecisionText.IdText, DecisionText.WhyNotId(new string('7', DecisionText.IdLength + 1), out _));
        // The space around an id does not count toward its length.
        Assert.Null(DecisionText.WhyNotId(" " + new string('7', DecisionText.IdLength) + " ", out _));
        Assert.Contains(DecisionText.IdLength.ToString(System.Globalization.CultureInfo.InvariantCulture), DecisionText.IdText);
    }

    [Theory]
    [InlineData("usdt", "USDT")]
    [InlineData(" Bnb ", "BNB")]
    [InlineData("1INCH", "1INCH")]
    [InlineData("ABCDEFGHIJ0123456789", "ABCDEFGHIJ0123456789")]
    public void The_code_of_an_asset_is_taken_in_capitals(string given, string code)
    {
        Assert.True(DecisionText.TryAsset(given, out var taken));
        Assert.Equal(code, taken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("US DT")]
    [InlineData("USD-T")]
    [InlineData("USDT;")]
    [InlineData("<b>")]
    [InlineData("ABCDEFGHIJ0123456789X")]
    // Letters of other alphabets, among them one whose capital is a plain letter.
    [InlineData("usd\u00e7")]
    [InlineData("usd\u0131")]
    [InlineData("\u0441\u0435")]
    public void What_is_no_code_of_letters_and_digits_is_not_taken_for_an_asset(string? given)
    {
        Assert.False(DecisionText.TryAsset(given, out var taken));
        Assert.Null(taken);
        Assert.Contains(DecisionText.AssetLength.ToString(System.Globalization.CultureInfo.InvariantCulture), DecisionText.FeeAssetText);
    }
}
