using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace ExchangePay.Core.Catalog;

/// <summary>
/// What the text of an address says by itself: its shape, the check it carries, and how it is written
/// where the whole of it is not needed. Only two families are known here: an address of 0x and forty
/// hexadecimal digits, whose capital letters are its check, and a Tron address, whose last characters
/// are. A mistyped address is money nobody gets back, and an exchange is not bound to make this check.
/// </summary>
public static class AddressText
{
    private const string Base58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const int HexDigits = 40;
    private const byte TronVersion = 0x41;
    private const int TronLength = 34;

    /// <summary>
    /// An address as a log or an error text shows it: its first six and last four characters. Enough to
    /// know it by next to the payout, and not the whole of what somebody else wrote.
    /// </summary>
    public static string Short(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Length <= 12 ? address : string.Concat(address.AsSpan(0, 6), "...", address.AsSpan(address.Length - 4));
    }

    /// <summary>True for 0x and forty hexadecimal digits, whatever their case.</summary>
    public static bool IsHex(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Length == HexDigits + 2
               && address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
               && address.AsSpan(2).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    }

    /// <summary>
    /// False only for a hexadecimal address that mixes capital and small letters in another way than its
    /// check asks (EIP-55). Letters of one case carry no check, and such an address passes.
    /// </summary>
    public static bool HexHolds(string address)
    {
        if (!IsHex(address))
            return false;
        var digits = address.AsSpan(2);
        bool capital = false, small = false;
        foreach (var c in digits)
        {
            capital |= c is >= 'A' and <= 'F';
            small |= c is >= 'a' and <= 'f';
        }
        if (!(capital && small))
            return true;

        Span<byte> lowered = stackalloc byte[HexDigits];
        for (var i = 0; i < HexDigits; i++)
            lowered[i] = (byte)char.ToLowerInvariant(digits[i]);
        var hash = Keccak256(lowered);
        for (var i = 0; i < HexDigits; i++)
        {
            var c = digits[i];
            if (c is >= '0' and <= '9')
                continue;
            // The i-th half byte of the hash decides the i-th letter: eight or more asks for a capital.
            var half = i % 2 == 0 ? hash[i / 2] >> 4 : hash[i / 2] & 0x0F;
            if (half >= 8 != c is >= 'A' and <= 'F')
                return false;
        }
        return true;
    }

    /// <summary>True for T and 33 characters of the Base58 alphabet.</summary>
    public static bool IsTronShape(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Length == TronLength && address[0] == 'T' && address.AsSpan().IndexOfAnyExcept(Base58) < 0;
    }

    /// <summary>
    /// True when the text is a Tron address whose last four bytes are the check of the others
    /// (Base58Check with Tron's version byte).
    /// </summary>
    public static bool TronHolds(string address)
    {
        if (!IsTronShape(address))
            return false;
        var value = BigInteger.Zero;
        foreach (var c in address)
            value = value * 58 + Base58.IndexOf(c, StringComparison.Ordinal);
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        // The version byte, twenty bytes of the address, four of the check. A number of another length is
        // no Tron address, whatever its first letter.
        if (bytes.Length != 25 || bytes[0] != TronVersion)
            return false;
        Span<byte> once = stackalloc byte[32];
        Span<byte> twice = stackalloc byte[32];
        SHA256.HashData(bytes.AsSpan(0, 21), once);
        SHA256.HashData(once, twice);
        return twice[..4].SequenceEqual(bytes.AsSpan(21));
    }

    // ---- Keccak-256 ---------------------------------------------------------------------------------
    // The hash of EIP-55 is the first Keccak, not the SHA-3 the platform offers: the two differ in one
    // padding byte, and the platform's is missing on some systems anyway. This is the plain permutation.

    private const int Rate = 136;

    private static readonly ulong[] RoundConstants =
    [
        0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
        0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
        0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008
    ];

    private static readonly int[] Rotations =
        [1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44];

    private static readonly int[] Lanes =
        [10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1];

    /// <summary>The 32 bytes of Keccak-256 of the input.</summary>
    public static byte[] Keccak256(ReadOnlySpan<byte> input) => Sponge(input, 0x01);

    /// <summary>
    /// The sponge with the byte that ends the input. 0x01 is Keccak-256; 0x06 is SHA3-256, which the
    /// tests use to hold every length of input against the platform's own.
    /// </summary>
    internal static byte[] Sponge(ReadOnlySpan<byte> input, byte ending)
    {
        var padded = new byte[(input.Length / Rate + 1) * Rate];
        input.CopyTo(padded);
        padded[input.Length] ^= ending;
        padded[^1] ^= 0x80;

        Span<ulong> state = stackalloc ulong[25];
        state.Clear();
        for (var offset = 0; offset < padded.Length; offset += Rate)
        {
            for (var i = 0; i < Rate / 8; i++)
                state[i] ^= BinaryPrimitives.ReadUInt64LittleEndian(padded.AsSpan(offset + 8 * i, 8));
            Permute(state);
        }

        var output = new byte[32];
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(8 * i, 8), state[i]);
        return output;
    }

    private static void Permute(Span<ulong> a)
    {
        Span<ulong> c = stackalloc ulong[5];
        for (var round = 0; round < 24; round++)
        {
            for (var x = 0; x < 5; x++)
                c[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
            for (var x = 0; x < 5; x++)
            {
                var d = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
                for (var y = 0; y < 25; y += 5)
                    a[y + x] ^= d;
            }

            var current = a[1];
            for (var i = 0; i < 24; i++)
            {
                var lane = Lanes[i];
                var next = a[lane];
                a[lane] = BitOperations.RotateLeft(current, Rotations[i]);
                current = next;
            }

            for (var y = 0; y < 25; y += 5)
            {
                for (var x = 0; x < 5; x++)
                    c[x] = a[y + x];
                for (var x = 0; x < 5; x++)
                    a[y + x] = c[x] ^ (~c[(x + 1) % 5] & c[(x + 2) % 5]);
            }

            a[0] ^= RoundConstants[round];
        }
    }
}
