using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using ExchangePay.Core;
using Microsoft.AspNetCore.DataProtection;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Encrypts API secrets before they are stored, with the server's data protection keys. The plain values
/// only exist in memory while a request to an exchange is built.
/// </summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("BTCPayServer.Plugins.ExchangePay.Secrets.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    /// <summary>False when the value was protected with keys this server no longer has, or is damaged.</summary>
    public bool TryUnprotect(string? protectedValue, [NotNullWhen(true)] out string? plain)
    {
        plain = null;
        if (string.IsNullOrEmpty(protectedValue))
            return false;
        try
        {
            plain = _protector.Unprotect(protectedValue);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public string ProtectCredentials(ExchangeCredentials credentials) =>
        Protect(JsonConvert.SerializeObject(new StoredCredentials
        {
            Key = credentials.ApiKey,
            Secret = credentials.ApiSecret,
            Passphrase = credentials.Passphrase
        }));

    public bool TryUnprotectCredentials(string? protectedValue, [NotNullWhen(true)] out ExchangeCredentials? credentials)
    {
        credentials = null;
        if (!TryUnprotect(protectedValue, out var json))
            return false;
        try
        {
            var stored = JsonConvert.DeserializeObject<StoredCredentials>(json);
            if (stored?.Key is null || stored.Secret is null)
                return false;
            credentials = new ExchangeCredentials(stored.Key, stored.Secret, stored.Passphrase);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A random token for a web address, 32 bytes as URL-safe text.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class StoredCredentials
    {
        [JsonProperty("k")]
        public string? Key { get; set; }
        [JsonProperty("s")]
        public string? Secret { get; set; }
        [JsonProperty("p", NullValueHandling = NullValueHandling.Ignore)]
        public string? Passphrase { get; set; }
    }
}
