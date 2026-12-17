using System.Globalization;
using System.Text.Json;

namespace ExchangePay.Core.Internal;

/// <summary>Lenient readers: exchanges send numbers as strings and the other way round.</summary>
internal static class Json
{
    public static string? Str(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p))
            return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    public static string RequiredStr(this JsonElement e, string name) =>
        e.Str(name) is { Length: > 0 } s ? s : throw new FormatException($"Field '{name}' is missing.");

    public static decimal? Dec(this JsonElement e, string name)
    {
        var s = e.Str(name);
        if (string.IsNullOrWhiteSpace(s))
            return null;
        return decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A number that may be missing or may not be a number at all: null instead of an error. For the fields
    /// an exchange leaves empty or fills with a word, where <see cref="Dec"/> would refuse the whole answer.
    /// </summary>
    public static decimal? Number(this JsonElement e, string name) =>
        decimal.TryParse(e.Str(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    public static long? Long(this JsonElement e, string name)
    {
        var s = e.Str(name);
        if (string.IsNullOrWhiteSpace(s))
            return null;
        return long.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    public static bool? Bool(this JsonElement e, string name)
    {
        var s = e.Str(name);
        return s switch
        {
            null => null,
            "true" or "True" or "1" => true,
            "false" or "False" or "0" => false,
            _ => null
        };
    }

    public static JsonElement? Obj(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind != JsonValueKind.Null ? p : null;

    public static IEnumerable<JsonElement> Arr(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray()
            : [];

    public static IEnumerable<JsonElement> Items(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    public static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    public static DateTimeOffset FromSeconds(long s) => DateTimeOffset.FromUnixTimeSeconds(s);

    public static string Inv(this decimal d) => d.ToString(CultureInfo.InvariantCulture);

    public static string Inv(this long l) => l.ToString(CultureInfo.InvariantCulture);

    public static string Inv(this int i) => i.ToString(CultureInfo.InvariantCulture);
}
