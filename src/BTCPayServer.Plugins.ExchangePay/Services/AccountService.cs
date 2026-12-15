using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>The exchange accounts of a store: connect, change, order, test and describe them.</summary>
public sealed class AccountService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    SecretProtector secrets,
    ExchangePayAssets assets,
    IStoreGateway stores,
    TimeProvider time,
    ILogger<AccountService> logger) : IDisposable
{
    public const int MaxAccountsPerStore = 50;
    public const int MaxLabelLength = 64;

    private static readonly JsonSerializerOptions CatalogueJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Raised after accounts of a store were added, changed or removed.</summary>
    public event Action<string>? Changed;

    // ---- Queries -------------------------------------------------------------------------------

    public async Task<IReadOnlyList<AccountView>> ListAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Accounts.AsNoTracking()
            .Where(a => a.StoreId == storeId)
            .OrderBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        return rows.Select(ToView).ToArray();
    }

    public async Task<AccountView?> GetAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
        return row is null ? null : ToView(row);
    }

    /// <summary>The stored row, credentials still protected. For the services that talk to the exchange.</summary>
    internal async Task<AccountData?> FindAsync(string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
    }

    /// <summary>The accounts payers may be sent to: enabled, receiving, and not rejected by the exchange.</summary>
    internal async Task<IReadOnlyList<AccountData>> GetReceivingAccountsAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking()
            .Where(a => a.StoreId == storeId && a.Enabled && a.Role == AccountRole.Receive && a.AuthFailedAt == null)
            .OrderBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The stored token of an account's webhook address, still protected, and nothing else of the account:
    /// what the check of a webhook call's address reads. Null when there is no such account or it has no
    /// webhook address, so that the two cost the database the same and give the caller the same.
    /// </summary>
    internal async Task<string?> FindWebhookTokenAsync(string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking()
            .Where(a => a.Id == accountId)
            .Select(a => a.WebhookToken)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The saved webhook token of an account of this store. No page and nothing else in the plugin asks for
    /// it: a webhook address is shown once, when it is made, and never read back.
    /// </summary>
    internal async Task<string?> GetWebhookTokenAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
        return row is not null && secrets.TryUnprotect(row.WebhookToken, out var token) ? token : null;
    }

    // ---- Testing a key -------------------------------------------------------------------------

    /// <summary>Asks the exchange who the key belongs to and what it may do, and applies the key policy.</summary>
    public Task<KeyTestResult> TestKeyAsync(string exchangeId, string? region, ExchangeCredentials credentials,
        CancellationToken cancellationToken = default) =>
        TestKeyAsync(exchangeId, region, null, credentials, cancellationToken);

    /// <summary>The same test for an exchange that wants the account holder's country with its requests.</summary>
    public async Task<KeyTestResult> TestKeyAsync(string exchangeId, string? region, string? country, ExchangeCredentials credentials,
        CancellationToken cancellationToken = default) =>
        (await ReadKeyAsync(exchangeId, region, country, credentials, cancellationToken)).Result;

    /// <summary>
    /// The key test and, when the exchange answered, what it lets this account and this key do. Whether a
    /// key may be saved is decided by the policy for receiving alone, as it always was: the other uses of a
    /// key are checked against the stored report (<see cref="CheckStoredKey"/>).
    /// </summary>
    private async Task<(KeyTestResult Result, AccountCapabilities? Capabilities)> ReadKeyAsync(string exchangeId, string? region,
        string? country, ExchangeCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (ExchangeRegistry.Find(exchangeId) is not { } descriptor)
            return (KeyTestResult.Failed("Unknown exchange."), null);
        if (ValidateCredentials(descriptor, region, credentials) is { Count: > 0 } invalid)
            return (new KeyTestResult(false, null, null, null, invalid, []), null);
        if (!TryNormalizeCountry(country, out country))
            return (KeyTestResult.Failed(InvalidCountry), null);

        IExchangeClient client;
        AccountInfo info;
        try
        {
            client = clients.GetClient(descriptor, region, country, credentials);
            info = await client.GetAccountAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (KeyTestResult.Failed(ErrorText.Describe(ex, credentials)), null);
        }

        var check = KeyPolicy.Check(info.Permissions, KeyUse.Receive);
        var uid = string.IsNullOrWhiteSpace(info.AccountId) ? null : info.AccountId.Trim();
        var capabilities = new AccountCapabilities
        {
            SupportsTrading = client.SupportsTrading,
            SupportsWithdrawal = client.SupportsWithdrawal,
            HasSeparateTradingWallet = client.HasSeparateTradingWallet,
            KeyReport = info.Permissions
        };
        return (new KeyTestResult(check.Ok, uid, DeriveAccountKey(descriptor.Id, uid, credentials.ApiKey),
            info.Permissions, check.Errors, check.Warnings), capabilities);
    }

    internal const string KeyNotReadText = "What this key may do has not been read from the exchange yet. Test the key.";
    internal const string MainDoesNotSellText = "A main account only receives transfers. It does not sell.";

    internal const string MainDoesNotWithdrawText = "A main account only receives transfers. It does not withdraw.";
    internal const string MainDoesNotPayText = "A main account only receives transfers. It pays no payouts.";
    internal const string StoppedPayingText = "This account pays no payouts any more, because it may no longer withdraw.";
    internal const string PayingNeedsWithdrawingText = "An account pays payouts by withdrawing. Switch \"This account may withdraw\" on as well.";

    internal static string NoWithdrawalText(string exchangeName) =>
        $"{exchangeName} does not let this account withdraw through its API, so it can't send funds to the main account.";

    internal static string UnknownNetworkText(string network) =>
        $"{network} is not a network of this account. Read the account's assets and networks again if it is new.";

    /// <summary>The stored list of transfer networks; an unreadable one reads as "any", as the planner reads it.</summary>
    internal static IReadOnlyList<string> ParseNetworks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(json) ?? [];
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return [];
        }
    }

    internal static string NoTradingText(string exchangeName) =>
        $"{exchangeName} does not let this account sell through its API, so it can't sell here.";

    internal static string UnknownTargetText(string asset) => $"{asset} is not an asset this server knows.";

    /// <summary>The asset an account sells for: empty means the store's choice; anything else must be in the catalog.</summary>
    private bool TryNormalizeTarget(string text, out string? target)
    {
        target = null;
        var code = text.Trim().ToUpperInvariant();
        if (code.Length == 0)
            return true;
        if (assets.Catalog.Find(code) is null)
            return false;
        target = code;
        return true;
    }

    /// <summary>
    /// What an account's key is used for. It follows from what the merchant allowed the account to do; a
    /// main account is only ever read.
    /// </summary>
    public static KeyUse KeyUseOf(AccountData account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var use = KeyUse.Receive;
        if (account.Role == AccountRole.Main)
            return use;
        if (account.MayTrade)
            use |= KeyUse.Trade;
        if (account.MayWithdraw)
            use |= KeyUse.Withdraw;
        return use;
    }

    /// <summary>
    /// The key check of settlement and payouts: the policy for the use of the account, applied to the report
    /// that is stored with the account. No exchange is asked. An account nothing is stored for does not pass.
    /// </summary>
    public static KeyCheckResult CheckStoredKey(AccountData account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return AccountCapabilities.Parse(account.Capabilities) is { } stored
            ? KeyPolicy.Check(stored.KeyReport, KeyUseOf(account))
            : new KeyCheckResult([KeyNotReadText], []);
    }

    /// <summary>
    /// Stores what a read with the saved key found. Only on the row as it was read: a key or region that
    /// was replaced in the meantime has a report of its own.
    /// </summary>
    private async Task StoreCapabilitiesAsync(AccountData read, AccountCapabilities capabilities, CancellationToken cancellationToken)
    {
        var (id, credentials, region) = (read.Id, read.Credentials, read.Region);
        var json = capabilities.Serialize();
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.Id == id && a.Credentials == credentials && a.Region == region).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Capabilities, json)
            .SetProperty(a => a.CapabilitiesAt, now), cancellationToken);
    }

    /// <summary>
    /// Reads again what the exchange lets an account and its key do, and stores it. The server does this by
    /// itself once a day. When the read fails nothing is written: the last answer stays, with its date.
    /// </summary>
    /// <returns>Null on success, otherwise what went wrong.</returns>
    internal async Task<string?> RefreshCapabilitiesInBackgroundAsync(string accountId, CancellationToken cancellationToken = default)
    {
        var row = await FindAsync(accountId, cancellationToken);
        if (row is null)
            return "The account was not found.";
        if (!secrets.TryUnprotectCredentials(row.Credentials, out var credentials))
            return "The stored API key can't be read on this server.";
        var (result, capabilities) = await ReadKeyAsync(row.Exchange, row.Region, row.Country, credentials, cancellationToken);
        if (capabilities is null)
        {
            var error = result.Errors.Count > 0 ? result.Errors[0] : "The exchange gave no answer.";
            logger.LogWarning("Account {AccountId}: reading what its key may do failed: {Error}", accountId, error);
            return error;
        }
        await StoreCapabilitiesAsync(row, capabilities, CancellationToken.None);
        if (!KeyPolicy.Check(capabilities.KeyReport, KeyUseOf(row)).Ok)
            logger.LogWarning("Account {AccountId}: its key does not pass the key check for what the account is used for", accountId);
        return null;
    }

    /// <summary>
    /// Tests the key an account already has. The key is read and used here, so a page can offer the test
    /// without ever holding the key.
    /// </summary>
    public async Task<KeyTestResult> TestStoredKeyAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        AccountData? row;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            row = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
        if (row is null)
            return KeyTestResult.Failed("The account was not found.");
        if (!secrets.TryUnprotectCredentials(row.Credentials, out var credentials))
            return KeyTestResult.Failed("The stored API key can't be read on this server. Enter the key again.");
        var (result, capabilities) = await ReadKeyAsync(row.Exchange, row.Region, row.Country, credentials, cancellationToken);
        // Whatever the policy says about the key, what the exchange reported is what is true now.
        if (capabilities is not null)
            await StoreCapabilitiesAsync(row, capabilities, CancellationToken.None);
        if (result.Ok && row.MoneyKeyRefusedAt is not null)
        {
            // A key that passes its test may move money again.
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            await db.Accounts.Where(a => a.Id == row.Id && a.Credentials == row.Credentials)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.MoneyKeyRefusedAt, (DateTimeOffset?)null), CancellationToken.None);
        }
        return result;
    }

    /// <summary>
    /// Exchange id and the exchange's account id; when the exchange reports no id, a fingerprint of the API
    /// key stands in for it.
    /// </summary>
    public static string DeriveAccountKey(string exchangeId, string? accountUid, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(accountUid))
            return $"{exchangeId}:{accountUid.Trim()}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        return $"{exchangeId}:k{hash[..16]}";
    }

    /// <summary>
    /// What the features that move money take for one exchange account: the account key when the exchange
    /// reported an account id, otherwise every account of that exchange whose key is only a fingerprint of
    /// an API key. Two API keys of one account that reports no id look like two accounts, and a mistake
    /// about that must never let two of them send money at once, so they all share one key.
    /// </summary>
    public static string HoldKey(string exchangeId, string? accountUid, string accountKey) =>
        string.IsNullOrWhiteSpace(accountUid) ? $"{exchangeId}:*" : accountKey;

    /// <summary>The hold key of a stored account.</summary>
    internal static string HoldKey(AccountData account) => HoldKey(account.Exchange, account.AccountUid, account.AccountKey);

    private static List<string> ValidateCredentials(ExchangeDescriptor descriptor, string? region, ExchangeCredentials credentials)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(credentials.ApiKey))
            errors.Add("The API key is missing.");
        if (string.IsNullOrWhiteSpace(credentials.ApiSecret))
            errors.Add("The API secret is missing.");
        if (descriptor.RequiresPassphrase && string.IsNullOrWhiteSpace(credentials.Passphrase))
            errors.Add($"{descriptor.DisplayName} needs the passphrase of the API key.");
        if (!string.IsNullOrWhiteSpace(region) &&
            !descriptor.Regions.Any(r => string.Equals(r.Id, region.Trim(), StringComparison.OrdinalIgnoreCase)))
            errors.Add($"Unknown region for {descriptor.DisplayName}.");
        return errors;
    }

    // ---- Changes -------------------------------------------------------------------------------

    public async Task<AccountResult> AddAsync(string storeId, AccountInput input, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(input);
        if (ExchangeRegistry.Find(input.Exchange) is not { } descriptor)
            return AccountResult.Failed("Unknown exchange.");
        if (!Enum.IsDefined(input.Role))
            return AccountResult.Failed("Unknown account role.");
        var label = NormalizeLabel(input.Label, descriptor.DisplayName);
        if (label is null)
            return AccountResult.Failed($"The label can have at most {MaxLabelLength} characters.");
        var region = NormalizeRegion(input.Region);
        if (!TryNormalizeCountry(input.Country, out var country))
            return AccountResult.Failed(InvalidCountry);
        var credentials = new ExchangeCredentials(input.ApiKey?.Trim() ?? "", input.ApiSecret?.Trim() ?? "",
            string.IsNullOrWhiteSpace(input.Passphrase) ? null : input.Passphrase.Trim());

        var (test, capabilities) = await ReadKeyAsync(descriptor.Id, region, country, credentials, cancellationToken);
        if (!test.Ok)
            return new AccountResult(null, test.Errors, test.Warnings);

        var now = time.GetUtcNow();
        var account = new AccountData
        {
            Id = NewId(),
            StoreId = storeId,
            Exchange = descriptor.Id,
            Region = region,
            Country = country,
            Label = label,
            Role = input.Role,
            Enabled = input.Enabled,
            Credentials = secrets.ProtectCredentials(credentials),
            AccountUid = test.AccountUid,
            AccountKey = test.AccountKey!,
            WebhookToken = descriptor.Webhook is null ? null : secrets.Protect(SecretProtector.NewToken()),
            WebhookSecret = string.IsNullOrWhiteSpace(input.WebhookSecret) ? null : secrets.Protect(input.WebhookSecret.Trim()),
            Capabilities = capabilities?.Serialize(),
            CapabilitiesAt = capabilities is null ? null : now,
            CreatedAt = now
        };

        // From here on the caller's patience no longer decides: the exchange accepted the key, so the account
        // is saved, and a caller that stops waiting hears "saved" and never "maybe".
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            if (await RoleConflictAsync(db, descriptor.Id, account.AccountUid, account.AccountKey, account.Role, null,
                    descriptor.DisplayName, CancellationToken.None) is { } conflict)
                return AccountResult.Failed(conflict);
            var existing = await db.Accounts.Where(a => a.StoreId == storeId).Select(a => a.Priority).ToListAsync(CancellationToken.None);
            if (existing.Count >= MaxAccountsPerStore)
                return AccountResult.Failed($"A store can have at most {MaxAccountsPerStore} exchange accounts.");
            account.Priority = existing.Count == 0 ? 0 : existing.Max() + 1;
            db.Accounts.Add(account);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        logger.LogInformation("Store {StoreId}: connected {Exchange} account {AccountId}", storeId, descriptor.Id, account.Id);

        // The catalogue is what makes the account usable at checkout; a failure here is shown on the account.
        var warnings = test.Warnings.ToList();
        if (await RefreshSavedAccountAsync(account.Id, cancellationToken) is { } catalogueWarning)
            warnings.Add(catalogueWarning);
        Changed?.Invoke(storeId);
        return new AccountResult(await GetAsync(storeId, account.Id, CancellationToken.None), [], warnings);
    }

    public async Task<AccountResult> UpdateAsync(string storeId, string accountId, AccountUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
        if (account is null)
            return AccountResult.Failed("The account was not found.");
        if (ExchangeRegistry.Find(account.Exchange) is not { } descriptor)
            return AccountResult.Failed("The exchange of this account is not supported by this version.");
        if (update.Role is { } role && !Enum.IsDefined(role))
            return AccountResult.Failed("Unknown account role.");

        string? label = null;
        if (update.Label is not null && (label = NormalizeLabel(update.Label, descriptor.DisplayName)) is null)
            return AccountResult.Failed($"The label can have at most {MaxLabelLength} characters.");

        var turnTradeOn = update.MayTrade == true && !account.MayTrade;
        if (turnTradeOn && account.Role == AccountRole.Main)
            return AccountResult.Failed(MainDoesNotSellText);
        string? target = null;
        if (update.SettlementTarget is not null && !TryNormalizeTarget(update.SettlementTarget, out target))
            return AccountResult.Failed(UnknownTargetText(update.SettlementTarget.Trim().ToUpperInvariant()));
        var turnWithdrawOn = update.MayWithdraw == true && !account.MayWithdraw;
        if (turnWithdrawOn && account.Role == AccountRole.Main)
            return AccountResult.Failed(MainDoesNotWithdrawText);
        // Paying payouts is a use of withdrawing: it is switched on only for
        // an account that may withdraw, at an exchange whose way of taking the fee is known.
        var turnPayoutsOn = update.PayPayouts == true && !account.PayPayouts;
        if (turnPayoutsOn && account.Role == AccountRole.Main)
            return AccountResult.Failed(MainDoesNotPayText);
        if (turnPayoutsOn && !(update.MayWithdraw ?? account.MayWithdraw))
            return AccountResult.Failed(PayingNeedsWithdrawingText);
        if (turnPayoutsOn && PayoutPlanner.FeeModeOf(account.Exchange) is null)
            return AccountResult.Failed(string.Format(CultureInfo.InvariantCulture, PayoutPlanner.FeeModeUnknownText, descriptor.DisplayName));
        string? networks = null;
        if (update.ForwardNetworks is not null)
        {
            // A network that is chosen already may stay chosen after the exchange stopped listing it.
            var known = ParseCatalogue(account.Catalogue).Select(n => n.NetworkId)
                .Concat(ParseNetworks(account.ForwardNetworks))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var chosen = new List<string>();
            foreach (var network in update.ForwardNetworks.Select(n => n?.Trim() ?? "").Where(n => n.Length > 0))
            {
                var id = known.FirstOrDefault(k => string.Equals(k, network, StringComparison.OrdinalIgnoreCase));
                if (id is null)
                    return AccountResult.Failed(UnknownNetworkText(network));
                if (!chosen.Contains(id, StringComparer.OrdinalIgnoreCase))
                    chosen.Add(id);
            }
            networks = chosen.Count == 0 ? "" : Newtonsoft.Json.JsonConvert.SerializeObject(chosen);
        }

        var region = update.Region is null ? account.Region : NormalizeRegion(update.Region);
        var country = account.Country;
        if (update.Country is not null && !TryNormalizeCountry(update.Country, out country))
            return AccountResult.Failed(InvalidCountry);
        var newKey = !string.IsNullOrWhiteSpace(update.ApiKey) || !string.IsNullOrWhiteSpace(update.ApiSecret);
        var regionChanged = !string.Equals(region, account.Region, StringComparison.OrdinalIgnoreCase);
        var warnings = new List<string>();
        string? protectedCredentials = null;
        var keyChanged = false;
        var stoppedPaying = false;
        AccountCapabilities? readCapabilities = null;

        if (newKey || regionChanged || turnTradeOn || turnWithdrawOn || turnPayoutsOn)
        {
            ExchangeCredentials? credentials;
            if (newKey)
                credentials = new ExchangeCredentials(update.ApiKey?.Trim() ?? "", update.ApiSecret?.Trim() ?? "",
                    string.IsNullOrWhiteSpace(update.Passphrase) ? null : update.Passphrase.Trim());
            else if (!secrets.TryUnprotectCredentials(account.Credentials, out credentials))
                return AccountResult.Failed("The stored API key can't be read on this server. Enter the key again.");

            var (test, capabilities) = await ReadKeyAsync(descriptor.Id, region, country, credentials, cancellationToken);
            if (!test.Ok)
                return new AccountResult(null, test.Errors, test.Warnings);
            warnings.AddRange(test.Warnings);
            readCapabilities = capabilities;
            // The key was tested for receiving; an account that sells needs it for selling too.
            // Switching the use on with a key that fails saves nothing. A new key for an account
            // that already sells is saved, because receiving must not stop, and the page says what is wrong.
            // The same holds for withdrawing: switching it on with a key that fails saves nothing.
            var mayTrade = update.MayTrade ?? account.MayTrade;
            var mayWithdraw = update.MayWithdraw ?? account.MayWithdraw;
            if ((mayTrade || mayWithdraw) && capabilities is not null)
            {
                var use = (mayTrade ? KeyUse.Trade : KeyUse.Receive) | (mayWithdraw ? KeyUse.Withdraw : KeyUse.Receive);
                var moneyCheck = KeyPolicy.Check(capabilities.KeyReport, use);
                var cannotSell = mayTrade && !capabilities.SupportsTrading ? NoTradingText(descriptor.DisplayName) : null;
                var cannotWithdraw = mayWithdraw && !capabilities.SupportsWithdrawal ? NoWithdrawalText(descriptor.DisplayName) : null;
                if (turnTradeOn && cannotSell is not null)
                    return new AccountResult(null, [cannotSell], moneyCheck.Warnings);
                // Paying payouts needs "may withdraw", so the key is checked for withdrawing here as well.
                if ((turnWithdrawOn || turnPayoutsOn) && cannotWithdraw is not null)
                    return new AccountResult(null, [cannotWithdraw], moneyCheck.Warnings);
                if ((turnTradeOn || turnWithdrawOn || turnPayoutsOn) && !moneyCheck.Ok)
                    return new AccountResult(null, moneyCheck.Errors, moneyCheck.Warnings);
                if (cannotSell is not null)
                    warnings.Add(cannotSell);
                if (cannotWithdraw is not null)
                    warnings.Add(cannotWithdraw);
                warnings.AddRange(moneyCheck.Errors.Concat(moneyCheck.Warnings).Where(w => !warnings.Contains(w)));
            }
            else if (turnTradeOn || turnWithdrawOn || turnPayoutsOn)
                return AccountResult.Failed(KeyNotReadText);
            // Reservations and deposits are filed under the account key: a key of another exchange
            // account must not silently take them over.
            if (test.AccountUid is not null && account.AccountUid is not null &&
                !string.Equals(test.AccountKey, account.AccountKey, StringComparison.Ordinal))
                return AccountResult.Failed("This key belongs to a different exchange account. Connect it as a new account instead.");
            // Without an account id from the exchange the stored key stays: the merchant says it is the same account.
            if (newKey)
                protectedCredentials = secrets.ProtectCredentials(credentials);
            // That word is enough for reading deposits. It is not enough for a request that moves money:
            // what the new key does not find proves nothing about a request the old key sent. So the change
            // is dated unless the exchange named the same account before and now.
            var sameAccountShown = test.AccountUid is not null && account.AccountUid is not null;
            keyChanged = !sameAccountShown && (regionChanged || !SameCredentials(account.Credentials, credentials));
        }

        // From here on the caller's patience no longer decides: everything that could refuse the change has
        // answered, so the change is saved, and a caller that stops waiting hears "saved" and never "maybe".
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            // The date of a changed key and the pause that may come with it are saved with the key or not at
            // all. The connection retries on its own, so the transaction is one unit it can run again.
            var refused = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
                // Held until the change is saved: a store's settings that name the account as the one to send
                // to are saved while holding it as well, so a role change and such a save never cross.
                await db.Database.ExecuteSqlRawAsync(LockAccountRow, [accountId], CancellationToken.None);
                var row = await db.Accounts.FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, CancellationToken.None);
                if (row is null)
                    return "The account was not found.";
                if (label is not null)
                    row.Label = label;
                if (update.Enabled is { } enabled)
                    row.Enabled = enabled;
                if (update.Role is { } newRole && newRole != row.Role)
                {
                    if (await WhyNotThisRoleAsync(db, row, newRole, descriptor.DisplayName, CancellationToken.None) is { } notThisRole)
                        return notThisRole;
                    row.Role = newRole;
                    // A main account is only read: what it was allowed to do as a receiving account ends.
                    if (newRole == AccountRole.Main)
                    {
                        row.MayTrade = false;
                        row.MayWithdraw = false;
                        row.PayPayouts = false;
                    }
                }
                row.Region = region;
                row.Country = country;
                if (protectedCredentials is not null)
                    row.Credentials = protectedCredentials;
                if (update.MayTrade is { } allowSelling)
                    row.MayTrade = allowSelling && row.Role != AccountRole.Main;
                if (update.SettlementTarget is not null)
                    row.SettlementTarget = target;
                if (update.MayWithdraw is { } allowWithdrawing)
                    row.MayWithdraw = allowWithdrawing && row.Role != AccountRole.Main;
                if (update.PayPayouts is { } allowPaying)
                    row.PayPayouts = allowPaying;
                // Never on without what it needs: an account that may not withdraw pays no payouts, and saying
                // so here keeps the switch from coming back on by itself when withdrawing is allowed again.
                stoppedPaying = row.PayPayouts && (row.Role == AccountRole.Main || !row.MayWithdraw);
                if (stoppedPaying)
                    row.PayPayouts = false;
                if (networks is not null)
                    row.ForwardNetworks = networks.Length == 0 ? null : networks;
                if (update.ClearWebhookSecret)
                    row.WebhookSecret = null;
                else if (!string.IsNullOrWhiteSpace(update.WebhookSecret))
                    row.WebhookSecret = secrets.Protect(update.WebhookSecret.Trim());
                if (descriptor.Webhook is not null && row.WebhookToken is null)
                    row.WebhookToken = secrets.Protect(SecretProtector.NewToken());
                // Saving is the merchant's way of saying "try again": polling resumes.
                row.AuthFailedAt = null;
                // The key the exchange refused for a sale, a withdrawal or a transfer may be right now.
                row.MoneyKeyRefusedAt = null;
                row.LastError = null;
                row.LastErrorAt = null;
                if (readCapabilities is not null)
                {
                    // The key was tested for this save, so what it may do was read in the same moment.
                    row.Capabilities = readCapabilities.Serialize();
                    row.CapabilitiesAt = time.GetUtcNow();
                }
                if (keyChanged)
                {
                    // The database's clock: the date is compared with the times of requests, and those may have
                    // been written by another server process.
                    row.KeyChangedAt = await db.NowAsync(CancellationToken.None);
                    await PauseForChangedKeyAsync(db, row.AccountKey, CancellationToken.None);
                }
                await db.SaveChangesAsync(CancellationToken.None);
                // A pool that was not planned because of what this account may do is looked at again.
                await SettlementLedger.PlanStoreNowAsync(db, storeId, CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
                return (string?)null;
            });
            if (refused is not null)
                return AccountResult.Failed(refused);
        }
        logger.LogInformation("Store {StoreId}: updated account {AccountId}", storeId, accountId);
        if (stoppedPaying)
            warnings.Add(StoppedPayingText);

        if (newKey || regionChanged)
        {
            if (await RefreshSavedAccountAsync(accountId, cancellationToken) is { } catalogueWarning)
                warnings.Add(catalogueWarning);
        }
        Changed?.Invoke(storeId);
        return new AccountResult(await GetAsync(storeId, accountId, CancellationToken.None), [], warnings);
    }

    internal const string MainAlsoReceivesText = "This exchange account receives payments on this server. A main account must never receive payments, so it can't be a main account as well.";
    internal const string ReceiveAlsoMainText = "This exchange account is a main account on this server. A main account must never receive payments, so it can't receive payments as well.";
    internal const string InvoiceHoldsReceivingAccountText = "An invoice still holds this account. Make it a main account once no invoice holds it.";
    internal const string TransferToMainOpenText = "A transfer to this account is planned or has not arrived yet. Change its role once it has arrived.";

    // The two texts below are shown where a role is refused for a reason the person cannot see on the page:
    // the other account may be in another store. They say what could not be told and what is left to do.
    internal static string MainMayAlsoReceiveText(string exchangeName) =>
        $"An account at {exchangeName} receives payments on this server, and the plugin can't tell whether it is the same exchange account as this one: " +
        $"{exchangeName} did not name the account behind the key of at least one of the two. A main account must never receive payments, " +
        $"so while the two can't be told apart this one can't be a main account. " +
        $"Use an account at another exchange as the main account, or remove the {exchangeName} account that receives payments first.";

    internal static string ReceiveMayAlsoBeMainText(string exchangeName) =>
        $"An account at {exchangeName} is a main account on this server, and the plugin can't tell whether it is the same exchange account as this one: " +
        $"{exchangeName} did not name the account behind the key of at least one of the two. A main account must never receive payments, " +
        $"so while the two can't be told apart this one can't receive payments. " +
        $"Receive payments with an account at another exchange, or use an account at another exchange as the main account.";

    /// <summary>
    /// Why an exchange account cannot have this role, or null. A main account must never receive customer
    /// payments: a transfer that arrives there could be taken for the payment of an invoice. So no exchange
    /// account is a main account in one place and a receiving account in another, in any store of this
    /// server. Where the exchange named no account id for one of the two, they cannot be told apart, and
    /// being at the same exchange is enough to refuse.
    /// </summary>
    internal static async Task<string?> RoleConflictAsync(ExchangePayDbContext db, string exchange, string? accountUid, string accountKey,
        AccountRole role, string? exceptAccountId, string exchangeName, CancellationToken cancellationToken)
    {
        var otherRole = role == AccountRole.Main ? AccountRole.Receive : AccountRole.Main;
        var others = await db.Accounts.AsNoTracking()
            .Where(a => a.Exchange == exchange && a.Role == otherRole && a.Id != exceptAccountId)
            .Select(a => new { a.AccountKey, a.AccountUid })
            .ToListAsync(cancellationToken);
        if (others.Any(a => string.Equals(a.AccountKey, accountKey, StringComparison.Ordinal)))
            return role == AccountRole.Main ? MainAlsoReceivesText : ReceiveAlsoMainText;
        var named = !string.IsNullOrWhiteSpace(accountUid);
        if (others.Any(a => !named || string.IsNullOrWhiteSpace(a.AccountUid)))
            return role == AccountRole.Main ? MainMayAlsoReceiveText(exchangeName) : ReceiveMayAlsoBeMainText(exchangeName);
        return null;
    }

    /// <summary>Why a saved account cannot change to this role now, or null.</summary>
    private static async Task<string?> WhyNotThisRoleAsync(ExchangePayDbContext db, AccountData row, AccountRole role, string exchangeName,
        CancellationToken cancellationToken)
    {
        if (await RoleConflictAsync(db, row.Exchange, row.AccountUid, row.AccountKey, role, row.Id, exchangeName, cancellationToken) is { } conflict)
            return conflict;
        var accountId = row.Id;
        if (role != AccountRole.Main && await NamedInSettingsAsync(db, accountId, cancellationToken))
            return NamedInSettingsText;
        if (role == AccountRole.Main)
            // Nothing a main account receives is stored, so the payment an invoice still waits for here would be lost.
            return await db.Reservations.AnyAsync(r => r.AccountId == accountId && r.Active, cancellationToken)
                ? InvoiceHoldsReceivingAccountText
                : null;
        // The arrival of a transfer is looked for in a main account's deposits, and never in a receiving one's.
        return await TransferOnItsWayAsync(db, accountId, cancellationToken) ? TransferToMainOpenText : null;
    }

    /// <summary>True when the key that was entered is, letter for letter, the key that is stored.</summary>
    private bool SameCredentials(string storedCredentials, ExchangeCredentials entered) =>
        secrets.TryUnprotectCredentials(storedCredentials, out var stored) &&
        string.Equals(stored.ApiKey, entered.ApiKey, StringComparison.Ordinal) &&
        string.Equals(stored.ApiSecret, entered.ApiSecret, StringComparison.Ordinal) &&
        string.Equals(stored.Passphrase ?? "", entered.Passphrase ?? "", StringComparison.Ordinal);

    /// <summary>
    /// Stops settlement on an exchange account whose key was changed while money is at stake there. The
    /// ledger of that account key describes the account the old key read, and nothing is sold or sent from
    /// an account that cannot be shown to be the same one. A person lifts the pause after comparing.
    /// </summary>
    private static async Task PauseForChangedKeyAsync(ExchangePayDbContext db, string accountKey, CancellationToken cancellationToken)
    {
        var atStake =
            await db.SettlementPools.AnyAsync(p => p.AccountKey == accountKey && (p.Available != 0 || p.Reserved != 0 || p.Shortfall != 0), cancellationToken) ||
            await db.SettlementRuns.AnyAsync(r => r.AccountKey == accountKey && r.FinishedAt == null, cancellationToken) ||
            await db.PayoutWithdrawals.Where(PayoutWithdrawals.OnItsWay).AnyAsync(w => w.AccountKey == accountKey, cancellationToken);
        if (!atStake)
            return;
        // A pause that already stands is left as it is: there is one per account and reason.
        const string insert =
            $"INSERT INTO \"{ExchangePayConstants.DatabaseSchema}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") " +
            "VALUES ({0}, {1}, {2}, '', now()) ON CONFLICT (\"Scope\", \"Reason\") WHERE \"LiftedAt\" IS NULL DO NOTHING";
        await db.Database.ExecuteSqlRawAsync(insert,
            [NewId(), SettlementPauseData.AccountScope(accountKey), nameof(SettlementPauseReason.KeyChanged)], cancellationToken);
    }

    /// <summary>What a caller is told when it stopped waiting for a catalogue read that goes on without it.</summary>
    public const string StillReadingText = "its assets and networks are still being read from the exchange and appear when that is done";

    /// <summary>
    /// Reads the catalogue of an account that was saved a moment ago. The account is saved either way, so
    /// nothing is thrown: a failure and a caller that stops waiting both come back as a warning to show.
    /// </summary>
    /// <returns>Null when the catalogue was read.</returns>
    private async Task<string?> RefreshSavedAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            return await JoinCatalogueReadAsync(accountId, null, background: false).WaitAsync(cancellationToken) is { } error
                ? $"The account was saved, but its assets and networks could not be read: {error}"
                : null;
        }
        catch (OperationCanceledException)
        {
            return $"The account was saved; {StillReadingText}.";
        }
    }

    internal const string RequestNotEndedText = "A sale, a transfer or a payout of this account has not ended. Delete the account once it has ended.";
    internal const string TransferNotArrivedText = "A transfer to this account is planned or has not arrived yet. Delete the account once it has arrived.";
    internal const string RequestStillLookedForText = "A request of this account was not found at the exchange and is still looked for with the account's key. Delete the account once that has ended.";

    private const string LockAccountRow =
        $"SELECT 1 FROM \"{ExchangePayConstants.DatabaseSchema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR UPDATE";

    /// <summary>
    /// Removes an account. Refused while an invoice still holds a claim on it: its payment could no longer
    /// be found. Disable the account instead and delete it when the open invoices are done. Refused as well
    /// while a request that moves money still needs the account: such a request can only be looked up at
    /// the exchange with the key of the account it was sent from.
    /// </summary>
    public async Task<AccountResult> DeleteAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // The questions and the removal are one transaction that holds the account's row from its start.
        // Whoever writes a new request for an account while holding that row either comes first and is
        // seen here, or finds the account gone. The connection retries on its own, so the transaction is
        // one unit it can run again.
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await db.Database.ExecuteSqlRawAsync(LockAccountRow, [accountId], cancellationToken);
            var row = await db.Accounts.FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
            if (row is null)
                return AccountResult.Failed("The account was not found.");
            if (await db.Reservations.AnyAsync(r => r.AccountId == accountId && r.Active, cancellationToken))
                return AccountResult.Failed("An invoice still holds this account. Disable the account and delete it once no invoice holds it.");
            if (await WhyStillNeededAsync(db, accountId, cancellationToken) is { } needed)
                return AccountResult.Failed(needed);
            // The store's pools of this exchange account are closed with the last row of the store that
            // reads it: nothing could sell or send what they hold any more.
            var accountKey = row.AccountKey;
            if (!await db.Accounts.AnyAsync(a => a.StoreId == storeId && a.AccountKey == accountKey && a.Id != accountId, cancellationToken))
                await SettlementLedger.ClosePoolsAsync(db, storeId, accountKey, cancellationToken);
            var view = ToView(row);
            db.AddressCache.RemoveRange(await db.AddressCache.Where(a => a.AccountId == accountId).ToListAsync(cancellationToken));
            db.Accounts.Remove(row);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new AccountResult(view, [], []);
        });
        if (!result.Ok)
            return result;
        logger.LogInformation("Store {StoreId}: removed account {AccountId}", storeId, accountId);
        Changed?.Invoke(storeId);
        return result;
    }

    /// <summary>
    /// Why an account cannot be removed yet, or null. A lookup is worth something only when it asks the
    /// exchange account the request was sent to, and it can be made only while the account's row and key
    /// exist. A row counts as ended when its time of ending is written.
    /// </summary>
    private static async Task<string?> WhyStillNeededAsync(ExchangePayDbContext db, string accountId, CancellationToken cancellationToken)
    {
        if (await NamedInSettingsAsync(db, accountId, cancellationToken))
            return NamedInSettingsText;
        if (await db.SettlementRuns.AnyAsync(r => r.AccountId == accountId && r.FinishedAt == null, cancellationToken) ||
            await db.PayoutWithdrawals.Where(PayoutWithdrawals.OnItsWay).AnyAsync(w => w.AccountId == accountId, cancellationToken))
            return RequestNotEndedText;
        if (await TransferOnItsWayAsync(db, accountId, cancellationToken))
            return TransferNotArrivedText;
        // A request that was settled as not sent can still turn up, and is looked for until its own date.
        var now = await db.NowAsync(cancellationToken);
        if (await db.SettlementSteps.AnyAsync(s => s.State == SettlementStepState.NotSent && s.LookupUntil > now &&
                db.SettlementRuns.Any(r => r.Id == s.RunId && r.AccountId == accountId), cancellationToken) ||
            await db.PayoutWithdrawals.AnyAsync(w => w.AccountId == accountId && w.LookupUntil > now &&
                (w.State == PayoutWithdrawalState.NotSent || w.State == PayoutWithdrawalState.Failed), cancellationToken))
            return RequestStillLookedForText;
        return null;
    }

    internal const string NamedInSettingsText =
        "A store's settlement settings name this account as its main account. Choose another one there, or none, first.";

    private const string NamedInSettings =
        $"SELECT EXISTS (SELECT 1 FROM \"{ExchangePayConstants.DatabaseSchema}\".\"StoreSettings\" " +
        "WHERE \"Settings\" -> 'Settlement' ->> 'MainAccountId' = {0}) AS \"Value\"";

    /// <summary>
    /// True while a store's settlement settings name this account as the main account to send to.
    /// Such settings are saved while holding the account's row, which the caller holds.
    /// </summary>
    private static Task<bool> NamedInSettingsAsync(ExchangePayDbContext db, string accountId, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<bool>(NamedInSettings, accountId).SingleAsync(cancellationToken);

    /// <summary>
    /// True while a transfer towards this account as a main account is open, or was sent and is still
    /// looked for there: the arrival can only be read with this account's key.
    /// </summary>
    private static Task<bool> TransferOnItsWayAsync(ExchangePayDbContext db, string accountId, CancellationToken cancellationToken) =>
        db.SettlementRuns.AnyAsync(r => r.DestinationId != null &&
            (r.FinishedAt == null || r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue) &&
            db.SettlementDestinations.Any(d => d.Id == r.DestinationId && d.MainAccountId == accountId), cancellationToken);

    /// <summary>
    /// Sets the order in which accounts are offered to invoices. Accounts that are not named keep their
    /// order and come after the named ones.
    /// </summary>
    public async Task ReorderAsync(string storeId, IReadOnlyList<string> accountIdsInOrder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accountIdsInOrder);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Accounts.Where(a => a.StoreId == storeId)
            .OrderBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        var named = accountIdsInOrder.Distinct(StringComparer.Ordinal)
            .Select(id => rows.FirstOrDefault(r => r.Id == id))
            .Where(r => r is not null).Select(r => r!)
            .ToList();
        var priority = 0;
        foreach (var row in named.Concat(rows.Except(named)))
            row.Priority = priority++;
        await db.SaveChangesAsync(cancellationToken);
        Changed?.Invoke(storeId);
    }

    /// <summary>The webhook address changes: the old one stops working at once.</summary>
    public async Task<string?> RegenerateWebhookTokenAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.Accounts.FirstOrDefaultAsync(a => a.StoreId == storeId && a.Id == accountId, cancellationToken);
        if (row is null || ExchangeRegistry.Find(row.Exchange)?.Webhook is null)
            return null;
        var token = SecretProtector.NewToken();
        row.WebhookToken = secrets.Protect(token);
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    // ---- Catalogue -----------------------------------------------------------------------------

    /// <summary>
    /// The longest a catalogue read may take. An exchange that describes assets one by one is read slowly
    /// on purpose when a store uses many assets.
    /// </summary>
    public static readonly TimeSpan CatalogueReadLimit = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How an account's last error starts when a catalogue read wrote it. It tells the reader what failed, and
    /// lets a later read that works take exactly its own note away.
    /// </summary>
    public const string CatalogueErrorPrefix = "Its assets and networks could not be read: ";

    // A read belongs to the account, not to whoever asked for it: a page that stops waiting does not stop
    // it, and whoever asks while it runs waits for the same read instead of sending the exchange a second one.
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _catalogueReads = new(StringComparer.Ordinal);
    private readonly KeyedLock _catalogueWrites = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Reads from the exchange which assets and networks the account can be paid on, and stores them.
    /// A caller that stops waiting gets an <see cref="OperationCanceledException"/>; the read goes on and
    /// stores what it finds.
    /// </summary>
    /// <returns>Null on success, otherwise what went wrong.</returns>
    public async Task<string?> RefreshCatalogueAsync(string storeId, string accountId, CancellationToken cancellationToken = default)
    {
        if (await GetAsync(storeId, accountId, cancellationToken) is null)
            return "The account was not found.";
        try
        {
            return await JoinCatalogueReadAsync(accountId, null, background: false).WaitAsync(cancellationToken);
        }
        finally
        {
            // Somebody looked after the account: whatever held its reads back is tried again at once.
            Changed?.Invoke(storeId);
        }
    }

    /// <summary>
    /// The same read, started by the server itself and not by a person: a passing failure is logged and
    /// returned but not written on the account, where it would stay until somebody looks.
    /// </summary>
    internal Task<string?> RefreshCatalogueInBackgroundAsync(string accountId, CancellationToken cancellationToken = default) =>
        JoinCatalogueReadAsync(accountId, null, background: true).WaitAsync(cancellationToken);

    /// <summary>True when the account's exchange describes assets one by one, so that its catalogue only covers the assets it was asked about.</summary>
    public static bool DescribesAssetsOneByOne(string exchange) => ExchangeRegistry.Find(exchange)?.CatalogueAssets is not null;

    /// <summary>
    /// Asks the exchange about one more asset and adds the answer to the stored catalogue. Only of use for
    /// an account whose exchange describes assets one by one (<see cref="DescribesAssetsOneByOne"/>); the
    /// catalogue of any other account already covers every asset. Like <see cref="RefreshCatalogueAsync"/>,
    /// the read goes on when the caller stops waiting.
    /// </summary>
    /// <returns>Null on success (the account may still not offer the asset), otherwise what went wrong.</returns>
    public async Task<string?> AskAboutAssetAsync(string storeId, string accountId, string asset, CancellationToken cancellationToken = default)
    {
        if (await GetAsync(storeId, accountId, cancellationToken) is not { } account)
            return "The account was not found.";
        if (assets.Catalog.Find(asset) is not { } definition)
            return "The asset is not known to this server.";
        if (!DescribesAssetsOneByOne(account.Exchange))
            return null;
        return await JoinCatalogueReadAsync(accountId, definition.Code, background: false).WaitAsync(cancellationToken);
    }

    private Task<string?> JoinCatalogueReadAsync(string accountId, string? onlyAsset, bool background) =>
        _catalogueReads.GetOrAdd(onlyAsset is null ? accountId : accountId + "\n" + onlyAsset,
            key => new Lazy<Task<string?>>(() => RunCatalogueReadAsync(key, accountId, onlyAsset, background))).Value;

    private async Task<string?> RunCatalogueReadAsync(string key, string accountId, string? onlyAsset, bool background)
    {
        // Leave the caller's path first: the entry is in the table before this read can finish and remove it.
        await Task.Yield();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(CatalogueReadLimit);
            try
            {
                // One read and one write of an account's catalogue at a time: a single asset that is added
                // must not be lost to a full read that started earlier and stores later.
                using var turn = await _catalogueWrites.AcquireAsync(accountId, limit.Token);
                return await RefreshCatalogueCoreAsync(accountId, onlyAsset, background, limit.Token);
            }
            catch (OperationCanceledException ex) when (!_stopping.IsCancellationRequested)
            {
                // The read ran into its own limit. Nobody may be waiting any more, so the account says it.
                var text = ErrorText.Describe(ex);
                if (!background)
                    await MarkErrorAsync(accountId, CatalogueErrorPrefix + text, false, CancellationToken.None);
                logger.LogWarning("Account {AccountId}: reading the catalogue was given up after {Limit}", accountId, CatalogueReadLimit);
                return text;
            }
        }
        catch (OperationCanceledException ex)
        {
            return ErrorText.Describe(ex);
        }
        catch (Exception ex)
        {
            logger.LogError("Account {AccountId}: reading the catalogue failed unexpectedly ({Error})", accountId, ex.GetType().Name);
            return ErrorText.Describe(ex);
        }
        finally
        {
            _catalogueReads.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The assets a full read names to the exchange. An exchange that describes assets one by one is asked
    /// about its usual ones and every asset the store has settings for. An exchange that tells the decimals
    /// of a withdrawal one asset per call is asked about the assets the account sends on: the one its sales
    /// end in, which need not be an asset a payer pays in, and every asset it holds a pool of. Both are read
    /// from the plugin's own tables, so a store that cannot be asked about does not hold this read up. An
    /// asset whose first payment was counted after the last read is named from the next read on.
    /// Null for the other exchanges, whose catalogue covers every asset and all there is to know about it.
    /// </summary>
    private async Task<IReadOnlyCollection<string>?> WantedCatalogueAssetsAsync(AccountData account, CancellationToken cancellationToken)
    {
        var descriptor = ExchangeRegistry.Find(account.Exchange);
        if (descriptor is null || (descriptor.CatalogueAssets is null && !descriptor.WithdrawPrecisionByAsset))
            return null;
        var wanted = new List<string>();
        if (descriptor.CatalogueAssets is { } usual)
        {
            wanted.AddRange(usual);
            if (await stores.FindAsync(account.StoreId, cancellationToken) is { } store)
                wanted.AddRange(StoreAssets.Configured(store, assets.All));
        }
        if (descriptor.WithdrawPrecisionByAsset)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            wanted.Add(SettlementSql.TargetOf(account, await SettlementSql.SettingsAsync(db, account.StoreId, share: false, cancellationToken)));
            wanted.AddRange(await db.SettlementPools.AsNoTracking()
                .Where(p => p.AccountKey == account.AccountKey).Select(p => p.Asset).Distinct().ToListAsync(cancellationToken));
        }
        return wanted.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<string?> RefreshCatalogueCoreAsync(string accountId, string? onlyAsset, bool background, CancellationToken cancellationToken)
    {
        var account = await FindAsync(accountId, cancellationToken);
        if (account is null)
            return "The account was not found.";
        ExchangeCredentials? credentials = null;
        try
        {
            secrets.TryUnprotectCredentials(account.Credentials, out credentials);
            var wanted = onlyAsset is null ? await WantedCatalogueAssetsAsync(account, cancellationToken) : [onlyAsset];
            var client = clients.GetClient(account, wanted, unhurried: background);
            var networks = await client.GetAssetNetworksAsync(cancellationToken);
            // Only assets that have a payment method are of any use, and exchange catalogues are large.
            var kept = networks.Where(n => assets.Catalog.Contains(n.Asset)).ToList();
            if (onlyAsset is not null)
            {
                // One asset was asked about: what is stored about the others stays as it is.
                kept = ParseCatalogue(account.Catalogue)
                    .Where(n => !string.Equals(n.Asset, onlyAsset, StringComparison.OrdinalIgnoreCase))
                    .Concat(kept.Where(n => string.Equals(n.Asset, onlyAsset, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }
            var now = time.GetUtcNow();
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (onlyAsset is null)
            {
                await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.Catalogue, SerializeCatalogue(kept))
                    .SetProperty(a => a.CatalogueAt, now), cancellationToken);
                // The read worked, so an older note that it failed is no longer true. Errors of other reads stay.
                await db.Accounts
                    .Where(a => a.Id == accountId && a.AuthFailedAt == null && a.LastError != null && a.LastError.StartsWith(CatalogueErrorPrefix))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(a => a.LastError, (string?)null)
                        .SetProperty(a => a.LastErrorAt, (DateTimeOffset?)null), cancellationToken);
            }
            else
                // The age of the catalogue is the age of its last full read.
                await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.Catalogue, SerializeCatalogue(kept)), cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var text = ErrorText.Describe(ex, credentials);
            // A stored key that cannot be read is as final as one the exchange refuses: the account is not
            // read until its key is entered again.
            var refused = ex is ExchangeApiException { IsAuthenticationError: true } or AccountUnavailableException;
            // A refused key is a state of the account whoever found it. Anything else that the server ran
            // into by itself is tried again later and would only be stale news on the account's page.
            if (refused || !background)
                await MarkErrorAsync(accountId, CatalogueErrorPrefix + text, refused, CancellationToken.None);
            logger.LogWarning("Account {AccountId}: reading the catalogue failed: {Error}", accountId, text);
            return text;
        }
    }

    /// <summary>Stops the reads that are still running when the server shuts down.</summary>
    public void Dispose() => _stopping.Cancel();

    public static string SerializeCatalogue(IEnumerable<AssetNetwork> networks) =>
        JsonSerializer.Serialize(networks, CatalogueJson);

    public static IReadOnlyList<AssetNetwork> ParseCatalogue(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<AssetNetwork>>(json, CatalogueJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // ---- Status written by the readers -----------------------------------------------------------

    internal async Task MarkErrorAsync(string accountId, string error, bool authenticationFailed, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (authenticationFailed)
            await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastError, error)
                .SetProperty(a => a.LastErrorAt, now)
                .SetProperty(a => a.AuthFailedAt, now), cancellationToken);
        else
            await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastError, error)
                .SetProperty(a => a.LastErrorAt, now), cancellationToken);
    }

    internal async Task MarkReadAsync(string accountKey, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.AccountKey == accountKey && a.AuthFailedAt == null).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.LastReadAt, at)
            .SetProperty(a => a.LastError, (string?)null)
            .SetProperty(a => a.LastErrorAt, (DateTimeOffset?)null), cancellationToken);
    }

    internal async Task MarkUsedAsync(string accountId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastUsedAt, at), cancellationToken);
    }

    // ---- Helpers -------------------------------------------------------------------------------

    internal AccountView ToView(AccountData row)
    {
        string? hint = null;
        var hasPassphrase = false;
        if (secrets.TryUnprotectCredentials(row.Credentials, out var credentials))
        {
            hint = MaskKey(credentials.ApiKey);
            hasPassphrase = !string.IsNullOrEmpty(credentials.Passphrase);
        }
        return new AccountView
        {
            Id = row.Id,
            StoreId = row.StoreId,
            Exchange = row.Exchange,
            ExchangeName = ExchangeRegistry.Find(row.Exchange)?.DisplayName ?? row.Exchange,
            Region = row.Region,
            Country = row.Country,
            Label = row.Label,
            Role = row.Role,
            Enabled = row.Enabled,
            Priority = row.Priority,
            AccountUid = row.AccountUid,
            AccountKey = row.AccountKey,
            ApiKeyHint = hint,
            HasPassphrase = hasPassphrase,
            HasWebhook = row.WebhookToken is not null,
            HasWebhookSecret = row.WebhookSecret is not null,
            Catalogue = ParseCatalogue(row.Catalogue),
            CatalogueAt = row.CatalogueAt,
            LastReadAt = row.LastReadAt,
            LastUsedAt = row.LastUsedAt,
            LastError = row.LastError,
            LastErrorAt = row.LastErrorAt,
            AuthFailedAt = row.AuthFailedAt,
            CreatedAt = row.CreatedAt,
            MayTrade = row.MayTrade,
            SettlementTarget = row.SettlementTarget,
            MayWithdraw = row.MayWithdraw,
            PayPayouts = row.PayPayouts,
            ForwardNetworks = ParseNetworks(row.ForwardNetworks),
            Capabilities = AccountCapabilities.Parse(row.Capabilities),
            CapabilitiesAt = row.CapabilitiesAt,
            KeyCheck = CheckStoredKey(row)
        };
    }

    /// <summary>The first four characters and stars: enough to recognise a key, useless to anyone else.</summary>
    public static string MaskKey(string apiKey) =>
        apiKey.Length <= 6 ? "***" : string.Concat(apiKey.AsSpan(0, 4), "***");

    private static string? NormalizeLabel(string? label, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(label) ? fallback : label.Trim();
        return text.Length > MaxLabelLength ? null : text;
    }

    private static string? NormalizeRegion(string? region) =>
        string.IsNullOrWhiteSpace(region) ? null : region.Trim().ToLowerInvariant();

    internal const string InvalidCountry = "The country must be a two-letter code, for example DE or US.";

    /// <summary>
    /// A country as the exchanges expect it: two letters in upper case. Empty means "no country". False when
    /// the text is something else: a wrong code is refused here, before any request carries it.
    /// </summary>
    public static bool TryNormalizeCountry(string? country, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(country))
            return true;
        var text = country.Trim();
        if (text.Length != 2 || !char.IsAsciiLetter(text[0]) || !char.IsAsciiLetter(text[1]))
            return false;
        normalized = text.ToUpperInvariant();
        return true;
    }

    internal static string NewId() => Guid.NewGuid().ToString("N");
}
