using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Deposit addresses of the accounts. An address is asked from the exchange once and reused for a while:
/// most exchanges keep one address per asset and network, but some let addresses expire.
/// </summary>
public sealed class AddressCacheService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    StoreSettingsService storeSettings,
    TimeProvider time)
{
    /// <summary>
    /// How long a stored address is used without asking the exchange again. What a store has until it, an
    /// exchange or an account is given another time (<see cref="ExchangePayStoreSettings.AddressMaxAgeMinutes"/>).
    /// </summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(ExchangePayStoreSettings.DefaultAddressMaxAgeMinutes);

    public const int MaxAddressLength = 256;

    /// <summary>The stored address when it is fresh, otherwise the exchange's answer, which is stored.</summary>
    /// <exception cref="ExchangeApiException">The exchange refused or the answer was unusable.</exception>
    public async Task<DepositAddress> GetAsync(AccountData account, string asset, string chain, string networkId,
        CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        // Zero: the exchange is asked for every invoice, for an exchange whose addresses change.
        var freshness = (await storeSettings.GetForAccountAsync(account.StoreId, account.Exchange, account.Id, cancellationToken)).AddressMaxAge;
        if (freshness > TimeSpan.Zero)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var cached = await db.AddressCache.AsNoTracking()
                .FirstOrDefaultAsync(a => a.AccountId == account.Id && a.Asset == asset && a.Chain == chain, cancellationToken);
            if (cached is not null && now - cached.FetchedAt < freshness && cached.FetchedAt <= now)
                return new DepositAddress
                {
                    Asset = cached.Asset,
                    Chain = cached.Chain,
                    NetworkId = cached.NetworkId,
                    Address = cached.Address,
                    Memo = cached.Memo
                };
        }

        var client = clients.GetClient(account);
        var fetched = await client.GetDepositAddressAsync(asset, chain, cancellationToken);
        var address = fetched.Address?.Trim();
        var memo = string.IsNullOrWhiteSpace(fetched.Memo) ? null : fetched.Memo.Trim();
        if (!IsUsable(address) || (memo is not null && !IsUsable(memo)))
            throw new ExchangeApiException(client.Exchange, null, null, "The exchange returned an unusable deposit address.");

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.AddressCache
                .FirstOrDefaultAsync(a => a.AccountId == account.Id && a.Asset == asset && a.Chain == chain, cancellationToken);
            if (row is null)
            {
                row = new AddressCacheData { AccountId = account.Id, Asset = asset, Chain = chain };
                db.AddressCache.Add(row);
            }
            row.NetworkId = networkId;
            row.Address = address!;
            row.Memo = memo;
            row.FetchedAt = now;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Two invoices asked for the same address at once: the other one stored it, which is as good.
            }
        }
        return new DepositAddress { Asset = asset, Chain = chain, NetworkId = networkId, Address = address!, Memo = memo };
    }

    /// <summary>Makes the next request ask the exchange again.</summary>
    public async Task InvalidateAsync(string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.AddressCache.Where(a => a.AccountId == accountId).ExecuteDeleteAsync(cancellationToken);
    }

    private static bool IsUsable(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxAddressLength && !value.Any(char.IsControl);
}
