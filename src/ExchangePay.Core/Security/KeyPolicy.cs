namespace ExchangePay.Core.Security;

public sealed record KeyCheckResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// What an account uses its key for. Every account reads its deposits, so receiving has no bit of its own:
/// it is the use with nothing added.
/// </summary>
[Flags]
public enum KeyUse
{
    /// <summary>The account only receives: the key reads and moves nothing.</summary>
    Receive = 0,
    /// <summary>The account also sells what it received.</summary>
    Trade = 1,
    /// <summary>The account also sends funds out.</summary>
    Withdraw = 2
}

/// <summary>What is accepted for an API key, depending on what the account is used for.</summary>
public static class KeyPolicy
{
    /// <summary>
    /// What is accepted for a key that is used for <paramref name="use"/>. Two ideas decide every use: a
    /// right the use needs must not be missing, and a withdraw right the use does not need is only
    /// tolerated behind an IP restriction.
    /// </summary>
    public static KeyCheckResult Check(KeyPermissionReport report, KeyUse use)
    {
        ArgumentNullException.ThrowIfNull(report);
        return use switch
        {
            // The two uses that are older than this method keep their own methods, so their answers and
            // their texts cannot change here.
            KeyUse.Receive => CheckReceiveKey(report),
            KeyUse.Withdraw => CheckSweepKey(report),
            KeyUse.Trade => CheckTradeKey(report),
            KeyUse.Trade | KeyUse.Withdraw => CheckTradeAndWithdrawKey(report),
            // A value that names no use is refused, not read as the nearest one: a key must never pass
            // a weaker check than the one its account needs.
            _ => throw new ArgumentOutOfRangeException(nameof(use), use, "This is not a use of a key.")
        };
    }

    /// <summary>A key that only receives payments should not be able to move money.</summary>
    public static KeyCheckResult CheckReceiveKey(KeyPermissionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var errors = new List<string>();
        var warnings = new List<string>(report.Notes);
        if (report.CanRead == false)
            errors.Add("This key can't read the account.");
        if (report.CanWithdraw == true && report.IpRestricted != true)
            errors.Add("This key can withdraw and is not restricted to an IP address. Use a key that can't withdraw, or restrict the key to your server's IP address.");
        else if (report.CanWithdraw == true)
            warnings.Add("This key can withdraw. Receiving payments needs that at very few exchanges; where it doesn't, a key that can't withdraw is safer.");
        if (report.CanTrade == true)
            warnings.Add("This key can trade. A key that can't trade is safer.");
        if (report.CanWithdraw is null || report.CanTrade is null)
            warnings.Add("The exchange doesn't report all of this key's permissions. Make sure it can do no more than you intend.");
        return new KeyCheckResult(errors, warnings);
    }

    /// <summary>A key that sends funds out must be able to withdraw and must be locked to the server's IP address.</summary>
    public static KeyCheckResult CheckSweepKey(KeyPermissionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var errors = new List<string>();
        var warnings = new List<string>(report.Notes);
        if (report.CanRead == false)
            errors.Add("This key can't read the account.");
        if (report.CanWithdraw == false)
            errors.Add("This key can't withdraw, so it can't send funds out.");
        if (report.IpRestricted == false)
            errors.Add("This key isn't restricted to an IP address. Restrict it to your server's IP address first.");
        if (report.IpRestricted is null)
            warnings.Add("The exchange doesn't report whether this key is IP-restricted. Make sure it is.");
        if (report.CanWithdraw is null)
            warnings.Add("The exchange doesn't report whether this key can withdraw.");
        if (report.CanTrade == true)
            warnings.Add("This key can also trade. A key that can only read and withdraw is safer.");
        return new KeyCheckResult(errors, warnings);
    }

    // A key that sells must be able to trade. It has no need to withdraw, so a withdraw right is treated as
    // on a receive key: an error unless the key is known to be IP restricted, and a warning then.
    private static KeyCheckResult CheckTradeKey(KeyPermissionReport report)
    {
        var errors = new List<string>();
        var warnings = new List<string>(report.Notes);
        if (report.CanRead == false)
            errors.Add("This key can't read the account.");
        if (report.CanTrade == false)
            errors.Add("This key can't trade, so it can't sell.");
        if (report.CanWithdraw == true && report.IpRestricted != true)
            errors.Add("This key can withdraw and is not restricted to an IP address. Use a key that can only read and trade, or restrict the key to your server's IP address.");
        if (report.CanTrade is null)
            warnings.Add("The exchange doesn't report whether this key can trade.");
        if (report.CanWithdraw == true && report.IpRestricted == true)
            warnings.Add("This key can withdraw. A key that can only read and trade is enough unless this account also sends funds out.");
        if (report.CanWithdraw is null)
            warnings.Add("The exchange doesn't report whether this key can withdraw. Make sure it can't, or that the key is restricted to your server's IP address.");
        return new KeyCheckResult(errors, warnings);
    }

    // A key that sells and sends funds out needs both rights and, like a key that only sends funds out, the IP restriction.
    // Where a rule is also a rule of that key or of the trade key, it has that key's text, so one
    // fault reads the same whatever else the account does.
    private static KeyCheckResult CheckTradeAndWithdrawKey(KeyPermissionReport report)
    {
        var errors = new List<string>();
        var warnings = new List<string>(report.Notes);
        if (report.CanRead == false)
            errors.Add("This key can't read the account.");
        if (report.CanTrade == false)
            errors.Add("This key can't trade, so it can't sell.");
        if (report.CanWithdraw == false)
            errors.Add("This key can't withdraw, so it can't send funds out.");
        if (report.IpRestricted == false)
            errors.Add("This key isn't restricted to an IP address. Restrict it to your server's IP address first.");
        if (report.CanTrade is null)
            warnings.Add("The exchange doesn't report whether this key can trade.");
        if (report.CanWithdraw is null)
            warnings.Add("The exchange doesn't report whether this key can withdraw.");
        if (report.IpRestricted is null)
            warnings.Add("The exchange doesn't report whether this key is IP-restricted. Make sure it is.");
        return new KeyCheckResult(errors, warnings);
    }
}
