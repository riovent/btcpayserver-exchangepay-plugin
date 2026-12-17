using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Catalog;

namespace ExchangePay.Core.Tests;

/// <summary>
/// What the text of an address says by itself: the check of a hexadecimal address, the check of a Tron
/// address, and the hash the first of them needs, which the platform does not have.
/// </summary>
public sealed class AddressTextTests
{
    // ---- The hash --------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470")]
    [InlineData("abc", "4e03657aea45a94fc7d47ba826c8d667c0d1e6e33a64a036ec44f58fa12d6c45")]
    [InlineData("The quick brown fox jumps over the lazy dog", "4d741b6f1eb29cb2a9b9911c82f56fa8d73b04959d3d9d222895df6c0b28aa15")]
    [InlineData("transfer(address,uint256)", "a9059cbb2ab09eb219583f4a59a5d0623ade346d962bcd4e46b11da047c9049b")]
    public void The_hash_of_a_text_is_the_one_everybody_knows(string text, string expected) =>
        Assert.Equal(expected, Convert.ToHexStringLower(AddressText.Keccak256(Encoding.ASCII.GetBytes(text))));

    [Fact]
    public void With_the_other_ending_byte_the_hash_is_the_platform_s_for_every_length_of_input()
    {
        // The two hashes are the same sponge and differ in the one byte that ends the input. Held against
        // the platform's, every length up to three blocks is covered, also the lengths that fill a block
        // to its last byte or leave one byte of it.
        if (!SHA3_256.IsSupported)
            return;
        var input = new byte[450];
        for (var i = 0; i < input.Length; i++)
            input[i] = (byte)(i * 31 + 7);
        for (var length = 0; length <= input.Length; length++)
            Assert.Equal(SHA3_256.HashData(input.AsSpan(0, length)), AddressText.Sponge(input.AsSpan(0, length), 0x06));
    }

    // ---- 0x and forty hexadecimal digits ---------------------------------------------------------

    [Theory]
    // The examples of the rule itself: capital and small letters as the check asks.
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed")]
    [InlineData("0xfB6916095ca1df60bB79Ce92cE3Ea74c37c5d359")]
    [InlineData("0xdbF03B407c01E7cD3CBea99509d93f8DDDC8C6FB")]
    [InlineData("0xD1220A0cf47c7B9Be7A2E6BA89F429762e7b9aDb")]
    [InlineData("0xdAC17F958D2ee523a2206206994597C13D831ec7")]
    // Letters of one case carry no check.
    [InlineData("0x52908400098527886E0F7030069857D2E4169EE7")]
    [InlineData("0x8617E340B3D01FA5F11F306F4090FD50E238070D")]
    [InlineData("0xde709f2102306220921060314715629080e2fb77")]
    [InlineData("0x27b1fdb04752bbc536007a920d24acb045561c26")]
    [InlineData("0X27B1FDB04752BBC536007A920D24ACB045561C26")]
    [InlineData("0x0000000000000000000000000000000000000000")]
    public void A_hexadecimal_address_whose_letters_are_as_its_check_asks_passes(string address)
    {
        Assert.True(AddressText.IsHex(address));
        Assert.True(AddressText.HexHolds(address));
    }

    [Theory]
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed")]
    [InlineData("0xfB6916095ca1df60bB79Ce92cE3Ea74c37c5d359")]
    [InlineData("0xdbF03B407c01E7cD3CBea99509d93f8DDDC8C6FB")]
    [InlineData("0xD1220A0cf47c7B9Be7A2E6BA89F429762e7b9aDb")]
    public void One_letter_of_the_other_case_and_the_address_no_longer_passes(string address)
    {
        // Every letter in turn: whichever one a hand changes, the check is against it.
        for (var i = 2; i < address.Length; i++)
        {
            var c = address[i];
            if (!char.IsLetter(c))
                continue;
            var changed = string.Concat(address.AsSpan(0, i), (char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToString(), address.AsSpan(i + 1));
            // An address left with letters of one case would carry no check any more; none of these is.
            Assert.False(AddressText.HexHolds(changed), changed);
        }
    }

    [Fact]
    public void A_wrong_digit_in_an_address_with_its_check_is_nearly_always_found()
    {
        // Another digit gives another hash, and with it another pattern of capitals. With 26 letters in
        // this address the pattern stays the same once in tens of millions of times.
        const string address = "0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed";
        var found = 0;
        var tried = 0;
        for (var i = 2; i < address.Length; i++)
        {
            if (!char.IsAsciiDigit(address[i]))
                continue;
            var other = address[i] == '9' ? '0' : (char)(address[i] + 1);
            tried++;
            if (!AddressText.HexHolds(string.Concat(address.AsSpan(0, i), other.ToString(), address.AsSpan(i + 1))))
                found++;
        }
        Assert.Equal(tried, found);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x")]
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAe")]
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAedd")]
    [InlineData("5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed00")]
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAeg")]
    [InlineData("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAеd")]
    public void What_is_not_0x_and_forty_hexadecimal_digits_is_no_hexadecimal_address(string text)
    {
        Assert.False(AddressText.IsHex(text));
        Assert.False(AddressText.HexHolds(text));
    }

    // ---- Tron ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")]
    [InlineData("TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC")]
    [InlineData("TLnAZ4XWmLqPSWQbLoh7sEBrnn9zv6i312")]
    public void A_Tron_address_whose_last_characters_are_the_check_of_the_others_passes(string address)
    {
        Assert.True(AddressText.IsTronShape(address));
        Assert.True(AddressText.TronHolds(address));
    }

    [Theory]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")]
    [InlineData("TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC")]
    public void One_wrong_character_and_a_Tron_address_no_longer_passes(string address)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        for (var i = 1; i < address.Length; i++)
        {
            var other = alphabet[(alphabet.IndexOf(address[i], StringComparison.Ordinal) + 1) % alphabet.Length];
            var changed = string.Concat(address.AsSpan(0, i), other.ToString(), address.AsSpan(i + 1));
            Assert.True(AddressText.IsTronShape(changed));
            Assert.False(AddressText.TronHolds(changed), changed);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("T")]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6")]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6tt")]
    [InlineData("T0RyWwFs9wTFGZg3JbrVriFbNfCug5tDeC")]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6т")]
    // An address of another chain in the same alphabet and of the same length.
    [InlineData("1BoatSLRHtKNngkdXEeobR76b53LETtpyT")]
    // Two addresses that begin with T but are a number too large or too small for 25 bytes with Tron's first one.
    [InlineData("Tzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("T111111111111111111111111111111111")]
    public void What_is_no_Tron_address_does_not_pass(string text) =>
        Assert.False(AddressText.TronHolds(text));

    // ---- The short form --------------------------------------------------------------------------

    [Theory]
    [InlineData("", "")]
    [InlineData("123456789012", "123456789012")]
    [InlineData("1234567890123", "123456...0123")]
    [InlineData("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", "TR7NHq...Lj6t")]
    public void The_short_form_of_an_address_is_its_first_six_and_last_four_characters(string address, string expected) =>
        Assert.Equal(expected, AddressText.Short(address));
}
