using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>
/// The lights of BTCPay Server's menu. The menu has three, and its own wallets use them the same way:
/// green for what works, grey for what is not in use, red for what is in use and does not work.
/// </summary>
public enum MenuLight
{
    /// <summary>Green.</summary>
    Fine,
    /// <summary>Grey: not in use, by the store's choice or because something is still to be set up.</summary>
    Off,
    /// <summary>Red: in use, and somebody has to look.</summary>
    Trouble
}

/// <summary>How an exchange account stands, as the menu says it. One of them at a time: the first that holds, in the order of <see cref="AccountHealth.Of"/>.</summary>
public enum AccountState
{
    Fine,
    /// <summary>The store switched it off.</summary>
    SwitchedOff,
    /// <summary>The exchange refused its key, or the stored key cannot be read. Nothing is read until the account is saved again.</summary>
    KeyRefused,
    /// <summary>The exchange refused its key when money was to be moved: it is left out of selling, forwarding and payouts.</summary>
    MoneyKeyRefused,
    /// <summary>A call to its exchange failed, and none has worked since.</summary>
    CallsFail,
    /// <summary>The server's own reads of its assets and networks failed several times in a row.</summary>
    ExchangeSilent,
    /// <summary>The store uses networks of it, and the exchange takes deposits on none of them now.</summary>
    DepositsClosed,
    /// <summary>Its assets and networks were never read.</summary>
    ListNotRead,
    /// <summary>Payers could be sent to it, but the store accepts nothing it takes.</summary>
    NothingToPay
}

/// <summary>What is known about an exchange account without asking its exchange: what the server noted on it while it worked.</summary>
public sealed record AccountSigns
{
    public bool Enabled { get; init; }
    public AccountRole Role { get; init; }
    public DateTimeOffset? AuthFailedAt { get; init; }
    public DateTimeOffset? MoneyKeyRefusedAt { get; init; }
    /// <summary>A call to the exchange failed, and no read of the account's deposits has worked since.</summary>
    public bool HasError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>The last read of its deposits that worked.</summary>
    public DateTimeOffset? LastReadAt { get; init; }
    /// <summary>The last full read of its assets and networks that worked.</summary>
    public DateTimeOffset? CatalogueAt { get; init; }
    /// <summary>How many of the server's own reads of its assets and networks failed in a row (<see cref="IBackgroundCatalogueReads"/>).</summary>
    public int BackgroundFailures { get; init; }
    /// <summary>When the last of them failed.</summary>
    public DateTimeOffset? BackgroundFailedAt { get; init; }
    /// <summary>The networks payers can be sent to it on: the store uses them and the exchange takes deposits.</summary>
    public int Open { get; init; }
    /// <summary>The networks the store uses on which its exchange takes no deposits now.</summary>
    public int Closed { get; init; }
}

/// <summary>The one place that says how an account stands and which light that is. Pure.</summary>
public static class AccountHealth
{
    /// <summary>
    /// A failed read that comes this soon after one that worked is no trouble yet. While an invoice waits
    /// an account is read every few seconds, so reads that keep failing pass this within minutes; one
    /// that failed alone never does.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>
    /// From this many failed reads in a row on, the server's own reads of an account's assets and networks
    /// count as trouble. The second try comes half an hour after the first, so one bad moment at the
    /// exchange stays below it.
    /// </summary>
    public const int SilentAfter = 2;

    /// <summary>
    /// How the account stands. What the store chose comes first, then what is wrong with the key, then
    /// what is wrong with the exchange's answers, and what payers can do with the account last: whether
    /// a network is open says little about an account the exchange does not let the server read.
    /// </summary>
    public static AccountState Of(AccountSigns signs)
    {
        ArgumentNullException.ThrowIfNull(signs);
        if (!signs.Enabled)
            return AccountState.SwitchedOff;
        if (signs.AuthFailedAt is not null)
            return AccountState.KeyRefused;
        if (signs.MoneyKeyRefusedAt is not null)
            return AccountState.MoneyKeyRefused;
        if (ErrorStands(signs))
            return AccountState.CallsFail;
        // A full read that worked after the last of these failures, as one a person asked for on the
        // account's page, makes them old news: the server's own count ends only with its own next read.
        if (signs.BackgroundFailures >= SilentAfter && !(signs.CatalogueAt > signs.BackgroundFailedAt))
            return AccountState.ExchangeSilent;
        // Payers are never sent to a main account, so no network of it is open or closed for them.
        if (signs.Role != AccountRole.Receive || signs.Open > 0)
            return AccountState.Fine;
        if (signs.Closed > 0)
            return AccountState.DepositsClosed;
        return signs.CatalogueAt is null ? AccountState.ListNotRead : AccountState.NothingToPay;
    }

    public static MenuLight LightOf(AccountState state) => state switch
    {
        AccountState.Fine => MenuLight.Fine,
        // Nothing is wrong with these three. The account is not in use, or not yet.
        AccountState.SwitchedOff or AccountState.ListNotRead or AccountState.NothingToPay => MenuLight.Off,
        _ => MenuLight.Trouble
    };

    /// <summary>
    /// True while the error noted on the account is the last word about it. A read of its deposits that
    /// works takes the note away, so there is a note only as long as none has worked.
    /// </summary>
    private static bool ErrorStands(AccountSigns signs)
    {
        if (!signs.HasError)
            return false;
        if (signs.LastErrorAt is not { } failedAt)
            return true;
        // The exchange answered the account's key after the error: the error is old news. An account is
        // read for deposits only while an invoice can be paid on it, so nothing else may come for hours.
        if (signs.CatalogueAt is { } listedAt && listedAt > failedAt)
            return false;
        return signs.LastReadAt is not { } readAt || failedAt - readAt >= Grace;
    }
}

/// <summary>What one asset on one network of an account is for the store's payers.</summary>
public enum MenuLineState
{
    /// <summary>Payers can be sent to the account on it.</summary>
    Open,
    /// <summary>The store uses it, and the exchange takes no deposits on it now.</summary>
    DepositsClosed,
    /// <summary>The store uses it, and payers are not sent to the account because its key was refused.</summary>
    KeyRefused,
    /// <summary>The store accepts the asset on other networks only.</summary>
    NotChosen,
    /// <summary>The account is switched off.</summary>
    AccountOff
}

/// <summary>One asset on one network of an account, as a line under the account in the menu.</summary>
/// <param name="Asset">The asset's code on this server.</param>
/// <param name="NetworkName">What the store calls the network.</param>
public sealed record MenuLine(string Asset, string NetworkId, string NetworkName, MenuLineState State)
{
    public MenuLight Light => State switch
    {
        MenuLineState.Open => MenuLight.Fine,
        MenuLineState.DepositsClosed or MenuLineState.KeyRefused => MenuLight.Trouble,
        _ => MenuLight.Off
    };

    /// <summary>The store wants payers to use the line, whether they can right now or not.</summary>
    public bool Used => State is MenuLineState.Open or MenuLineState.DepositsClosed or MenuLineState.KeyRefused;
}

/// <summary>The lines of an account for the menu. Pure.</summary>
public static class MenuLines
{
    /// <summary>
    /// A line for every network of every asset the store accepts, as far as the account lists it and a
    /// payer could ever be given an address on it. An account lists some networks under two codes, and
    /// the checkout takes the first that is open, so a network is one line here and open when one of its
    /// codes is. In the order the page of the account's assets and networks has: by asset, well-known
    /// networks first.
    /// </summary>
    /// <param name="configured">The assets the store has settings for (<see cref="StoreAssets.Describe"/>).</param>
    public static List<MenuLine> Of(IReadOnlyList<AssetNetwork> catalogue, IReadOnlyList<StoreAsset> configured, NameBook names,
        bool enabled, bool keyRefused)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(names);
        // Settings that cannot be read accept nothing (StoreAssets.Describe), so they need no word here.
        var accepted = configured.Where(a => a.Accepted)
            .ToDictionary(a => a.Asset.Code, StringComparer.OrdinalIgnoreCase);
        if (accepted.Count == 0)
            return [];
        return catalogue
            .Where(n => NetworkOptions.NamesItsNetwork(n) && !NetworkOptions.IsLightning(n) && accepted.ContainsKey(n.Asset))
            .GroupBy(n => (Asset: accepted[n.Asset].Asset.Code, n.NetworkId))
            .Select(codes =>
            {
                var chosen = accepted[codes.Key.Asset].Limit is not { } limit || limit.Contains(codes.Key.NetworkId, StringComparer.Ordinal);
                var open = codes.Any(n => n.DepositEnabled);
                var state = !enabled ? MenuLineState.AccountOff
                    : !chosen ? MenuLineState.NotChosen
                    : keyRefused ? MenuLineState.KeyRefused
                    : open ? MenuLineState.Open
                    : MenuLineState.DepositsClosed;
                var first = codes.First();
                return new MenuLine(codes.Key.Asset, codes.Key.NetworkId, names.Network(codes.Key.NetworkId, first.ChainName ?? first.Chain), state);
            })
            .OrderBy(line => line.Asset, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => NetworkOptions.CatalogPlace(line.NetworkId))
            .ThenBy(line => line.NetworkName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(line => line.NetworkId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The lines the menu has room for, in the order they came in. Where there are more, what is wrong
    /// stays in sight before what works, and what the store does not use goes first.
    /// </summary>
    public static IReadOnlyList<MenuLine> Fitting(IReadOnlyList<MenuLine> lines, int most)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count <= most)
            return lines;
        return lines.Select((line, place) => (line, place))
            .OrderBy(x => x.line.Light switch { MenuLight.Trouble => 0, MenuLight.Fine => 1, _ => 2 })
            .ThenBy(x => x.place)
            .Take(most)
            .OrderBy(x => x.place)
            .Select(x => x.line)
            .ToArray();
    }
}

/// <summary>One exchange account as the menu shows it.</summary>
public sealed record MenuAccount
{
    public required string Id { get; init; }
    /// <summary>What the store calls the account.</summary>
    public required string Label { get; init; }
    public required string ExchangeName { get; init; }
    public AccountRole Role { get; init; }
    public AccountState State { get; init; }
    public MenuLight Light => AccountHealth.LightOf(State);
    /// <summary><see cref="AccountSigns.Open"/>.</summary>
    public int Open { get; init; }
    /// <summary><see cref="AccountSigns.Closed"/>.</summary>
    public int Closed { get; init; }
    /// <summary><see cref="AccountSigns.BackgroundFailures"/>.</summary>
    public int BackgroundFailures { get; init; }
    /// <summary>The lines shown under the account while one of its pages is open: <see cref="WalletsMenuViewModel.MostLines"/> at most.</summary>
    public IReadOnlyList<MenuLine> Lines { get; init; } = [];
    /// <summary>How many lines the account has, shown or not.</summary>
    public int LinesInAll { get; init; }

    /// <summary>
    /// The lines shown under the account while none of its pages is open: the networks the store uses on
    /// which the exchange takes no deposits now, as long as the account's own light is green. A green
    /// light does not say that one network is closed, so these lines do. An account with another light
    /// says by itself what is wrong.
    /// </summary>
    public IReadOnlyList<MenuLine> ClosedLines => State == AccountState.Fine
        ? Lines.Where(line => line.State == MenuLineState.DepositsClosed).Take(WalletsMenuViewModel.MostClosedLines).ToArray()
        : [];

    /// <summary>How many closed networks <see cref="ClosedLines"/> has no room for.</summary>
    public int ClosedLeftOut => State == AccountState.Fine ? Math.Max(0, Closed - ClosedLines.Count) : 0;
}

/// <summary>The accounts the menu has no room for, as one line.</summary>
/// <param name="InAll">How many accounts the store has, shown or not.</param>
/// <param name="Light">Red when one of the accounts that are not shown is in trouble; green when one of them works and none is in trouble.</param>
public sealed record MenuRest(int InAll, MenuLight Light);

/// <summary>The store's exchange accounts in the "Wallets" part of BTCPay Server's menu.</summary>
public sealed record WalletsMenuViewModel
{
    /// <summary>The most accounts the menu shows. A store with more gets a line that leads to the list of all of them.</summary>
    public const int MostAccounts = 8;
    /// <summary>The most lines the menu shows under an account. The page of its assets and networks has them all.</summary>
    public const int MostLines = 8;
    /// <summary>The most closed networks the menu shows under an account whose page is not open.</summary>
    public const int MostClosedLines = 3;

    public required string StoreId { get; init; }
    /// <summary>Every account of the store, in the store's order.</summary>
    public IReadOnlyList<MenuAccount> Accounts { get; init; } = [];

    /// <summary>
    /// The accounts the menu shows, in the store's order. Where the store has more than fit, the account
    /// whose page is open is always among them, and an account in trouble comes before one that is not:
    /// what somebody has to look at stays in sight.
    /// </summary>
    /// <param name="open">The account whose page is open, if one is.</param>
    public IReadOnlyList<MenuAccount> Shown(string? open)
    {
        if (Accounts.Count <= MostAccounts)
            return Accounts;
        return Accounts.Select((account, place) => (account, place))
            .OrderBy(x => string.Equals(x.account.Id, open, StringComparison.Ordinal) ? 0 : x.account.Light == MenuLight.Trouble ? 1 : 2)
            .ThenBy(x => x.place)
            .Take(MostAccounts)
            .OrderBy(x => x.place)
            .Select(x => x.account)
            .ToArray();
    }

    /// <summary>The line for the accounts that <see cref="Shown"/> left out. Null when it left none out.</summary>
    public MenuRest? Rest(IReadOnlyList<MenuAccount> shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        var hidden = Accounts.Except(shown).ToList();
        if (hidden.Count == 0)
            return null;
        var light = hidden.Any(a => a.Light == MenuLight.Trouble) ? MenuLight.Trouble
            : hidden.Any(a => a.Light == MenuLight.Fine) ? MenuLight.Fine
            : MenuLight.Off;
        return new MenuRest(Accounts.Count, light);
    }
}

/// <summary>A sentence of the menu before it is translated: the text the translations are looked up by, and what goes into it.</summary>
public sealed record MenuWords(string Text, params object[] Arguments);

/// <summary>What the lights of the menu mean, in words. The same words stand on the account's own page.</summary>
public static class MenuTexts
{
    /// <summary>The name of the style BTCPay Server's own pages give a light.</summary>
    public static string StyleOf(MenuLight light) => light switch
    {
        MenuLight.Fine => "enabled",
        MenuLight.Trouble => "disabled",
        _ => "pending"
    };

    /// <summary>Why the account has its light.</summary>
    public static MenuWords Of(MenuAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.State switch
        {
            AccountState.SwitchedOff => new("Switched off."),
            AccountState.KeyRefused => new("Its key does not work: the exchange refused it, or the stored key can't be read on this server. Check the key and enter it again on the account's page."),
            AccountState.MoneyKeyRefused => new("The exchange refused its key when money was to be moved. Check what the key may do, then test it."),
            AccountState.CallsFail => new("A call to the exchange failed, and no read of the account has worked since."),
            AccountState.ExchangeSilent => new("Its assets and networks could not be read the last {0} times.", account.BackgroundFailures),
            AccountState.DepositsClosed => new("The exchange takes no deposits now on any network the store uses here."),
            AccountState.ListNotRead => new("Its assets and networks have not been read yet."),
            AccountState.NothingToPay => new("Nothing can be paid here yet: the store accepts nothing this account takes."),
            _ when account.Role != AccountRole.Receive => new("No trouble. A main account only receives transfers."),
            _ when account.Closed > 0 => new("No trouble. Networks payers can pay on here: {0}. Closed at the exchange now: {1}.", account.Open, account.Closed),
            _ => new("No trouble. Networks payers can pay on here: {0}.", account.Open)
        };
    }

    /// <summary>Why the line has its light.</summary>
    public static MenuWords Of(MenuLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.State switch
        {
            MenuLineState.Open => new("Payers can pay {0} on {1} here.", line.Asset, line.NetworkName),
            MenuLineState.DepositsClosed => new("The exchange takes no {0} deposits on {1} now.", line.Asset, line.NetworkName),
            MenuLineState.KeyRefused => new("Payers are not sent here: the exchange refused the account's key."),
            MenuLineState.NotChosen => new("The store does not accept {0} on {1}.", line.Asset, line.NetworkName),
            _ => new("Payers are not sent here: the account is switched off.")
        };
    }

    /// <summary>What the line for the closed networks that are not shown says.</summary>
    public static MenuWords OfClosedLeftOut(int count) => count == 1
        ? new("The exchange takes no deposits now on one more network the store uses here.")
        : new("The exchange takes no deposits now on {0} more networks the store uses here.", count);

    /// <summary>What the one line of a store without an exchange account says.</summary>
    public static MenuWords OfNoAccounts { get; } = new("The store has no exchange account yet. Add one to be paid into it.");

    /// <summary>What the line for the accounts that are not shown says about them.</summary>
    public static MenuWords Of(MenuRest rest)
    {
        ArgumentNullException.ThrowIfNull(rest);
        return rest.Light switch
        {
            MenuLight.Trouble => new("An account that is not shown here is in trouble."),
            MenuLight.Fine => new("No trouble with the accounts that are not shown here."),
            _ => new("The accounts that are not shown here are not in use.")
        };
    }
}
