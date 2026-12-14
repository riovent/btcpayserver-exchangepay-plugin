using ExchangePay.Core.Security;

namespace ExchangePay.Core.Tests;

public class KeyPolicyTests
{
    private const KeyUse TradeAndWithdraw = KeyUse.Trade | KeyUse.Withdraw;

    // Every text the policy gives, written out: a merchant acts on these words, so a change to one of them
    // has to be made here too and cannot slip in.
    private const string CannotRead = "This key can't read the account.";
    private const string CannotTrade = "This key can't trade, so it can't sell.";
    private const string CannotWithdraw = "This key can't withdraw, so it can't send funds out.";
    private const string NotIpRestricted = "This key isn't restricted to an IP address. Restrict it to your server's IP address first.";
    private const string ReceiveKeyWithdrawsOpenly = "This key can withdraw and is not restricted to an IP address. Use a key that can't withdraw, or restrict the key to your server's IP address.";
    private const string TradeKeyWithdrawsOpenly = "This key can withdraw and is not restricted to an IP address. Use a key that can only read and trade, or restrict the key to your server's IP address.";
    private const string ReceiveKeyWithdraws = "This key can withdraw. Receiving payments needs that at very few exchanges; where it doesn't, a key that can't withdraw is safer.";
    private const string TradeKeyWithdraws = "This key can withdraw. A key that can only read and trade is enough unless this account also sends funds out.";
    private const string ReceiveKeyTrades = "This key can trade. A key that can't trade is safer.";
    private const string WithdrawKeyTrades = "This key can also trade. A key that can only read and withdraw is safer.";
    private const string RightsNotReported = "The exchange doesn't report all of this key's permissions. Make sure it can do no more than you intend.";
    private const string TradeNotReported = "The exchange doesn't report whether this key can trade.";
    private const string WithdrawNotReported = "The exchange doesn't report whether this key can withdraw.";
    private const string UnwantedWithdrawNotReported = "The exchange doesn't report whether this key can withdraw. Make sure it can't, or that the key is restricted to your server's IP address.";
    private const string IpNotReported = "The exchange doesn't report whether this key is IP-restricted. Make sure it is.";

    private sealed record Rule(string Text, Func<KeyPermissionReport, bool> Holds);

    // The policy as a table: for each use its rules, in the order their texts are given. The tests below
    // hold the method against this table for every report there is.
    private static Rule[] ErrorsOf(KeyUse use) => use switch
    {
        KeyUse.Receive =>
        [
            new(CannotRead, r => r.CanRead == false),
            new(ReceiveKeyWithdrawsOpenly, r => r.CanWithdraw == true && r.IpRestricted != true)
        ],
        KeyUse.Trade =>
        [
            new(CannotRead, r => r.CanRead == false),
            new(CannotTrade, r => r.CanTrade == false),
            new(TradeKeyWithdrawsOpenly, r => r.CanWithdraw == true && r.IpRestricted != true)
        ],
        KeyUse.Withdraw =>
        [
            new(CannotRead, r => r.CanRead == false),
            new(CannotWithdraw, r => r.CanWithdraw == false),
            new(NotIpRestricted, r => r.IpRestricted == false)
        ],
        TradeAndWithdraw =>
        [
            new(CannotRead, r => r.CanRead == false),
            new(CannotTrade, r => r.CanTrade == false),
            new(CannotWithdraw, r => r.CanWithdraw == false),
            new(NotIpRestricted, r => r.IpRestricted == false)
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(use))
    };

    private static Rule[] WarningsOf(KeyUse use) => use switch
    {
        KeyUse.Receive =>
        [
            new(ReceiveKeyWithdraws, r => r.CanWithdraw == true && r.IpRestricted == true),
            new(ReceiveKeyTrades, r => r.CanTrade == true),
            new(RightsNotReported, r => r.CanWithdraw is null || r.CanTrade is null)
        ],
        KeyUse.Trade =>
        [
            new(TradeNotReported, r => r.CanTrade is null),
            new(TradeKeyWithdraws, r => r.CanWithdraw == true && r.IpRestricted == true),
            new(UnwantedWithdrawNotReported, r => r.CanWithdraw is null)
        ],
        KeyUse.Withdraw =>
        [
            new(IpNotReported, r => r.IpRestricted is null),
            new(WithdrawNotReported, r => r.CanWithdraw is null),
            new(WithdrawKeyTrades, r => r.CanTrade == true)
        ],
        TradeAndWithdraw =>
        [
            new(TradeNotReported, r => r.CanTrade is null),
            new(WithdrawNotReported, r => r.CanWithdraw is null),
            new(IpNotReported, r => r.IpRestricted is null)
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(use))
    };

    private static readonly bool?[] Answers = [null, true, false];

    // Every report the four answers can form, 3 * 3 * 3 * 3 = 81 of them, each once without a note of the
    // exchange and once with one.
    private static IEnumerable<KeyPermissionReport> EveryReport() =>
        from notes in new[] { Array.Empty<string>(), ["A note of the exchange."] }
        from read in Answers
        from trade in Answers
        from withdraw in Answers
        from ip in Answers
        select new KeyPermissionReport { CanRead = read, CanTrade = trade, CanWithdraw = withdraw, IpRestricted = ip, Notes = notes };

    private static KeyPermissionReport Report(bool? read, bool? trade, bool? withdraw, bool? ip) =>
        new() { CanRead = read, CanTrade = trade, CanWithdraw = withdraw, IpRestricted = ip };

    private static string Describe(KeyPermissionReport r) =>
        $"read {r.CanRead?.ToString() ?? "null"}, trade {r.CanTrade?.ToString() ?? "null"}, withdraw {r.CanWithdraw?.ToString() ?? "null"}, IP {r.IpRestricted?.ToString() ?? "null"}, {r.Notes.Count} notes";

    // Names the use and the report when two lists differ; with 162 reports in a loop the bare lists would
    // not say which one failed.
    private static void AssertTexts(IEnumerable<string> expected, IReadOnlyList<string> actual, KeyUse use, KeyPermissionReport report)
    {
        var wanted = expected.ToArray();
        Assert.True(wanted.SequenceEqual(actual),
            $"{use} with {Describe(report)}: expected [{string.Join(" | ", wanted)}], got [{string.Join(" | ", actual)}]");
    }

    public static TheoryData<KeyUse> EveryUse => new() { KeyUse.Receive, KeyUse.Trade, KeyUse.Withdraw, TradeAndWithdraw };

    [Fact]
    public void The_table_of_reports_holds_each_of_the_81_twice()
    {
        var reports = EveryReport().ToList();
        Assert.Equal(162, reports.Count);
        Assert.Equal(81, reports.Select(r => (r.CanRead, r.CanTrade, r.CanWithdraw, r.IpRestricted)).Distinct().Count());
        Assert.Equal(81, reports.Count(r => r.Notes.Count == 0));
    }

    [Fact]
    public void Receive_answers_as_CheckReceiveKey_for_every_report()
    {
        foreach (var report in EveryReport())
        {
            var old = KeyPolicy.CheckReceiveKey(report);
            var result = KeyPolicy.Check(report, KeyUse.Receive);
            AssertTexts(old.Errors, result.Errors, KeyUse.Receive, report);
            AssertTexts(old.Warnings, result.Warnings, KeyUse.Receive, report);
        }
    }

    [Fact]
    public void Withdraw_answers_as_CheckSweepKey_for_every_report()
    {
        foreach (var report in EveryReport())
        {
            var old = KeyPolicy.CheckSweepKey(report);
            var result = KeyPolicy.Check(report, KeyUse.Withdraw);
            AssertTexts(old.Errors, result.Errors, KeyUse.Withdraw, report);
            AssertTexts(old.Warnings, result.Warnings, KeyUse.Withdraw, report);
        }
    }

    [Theory]
    [MemberData(nameof(EveryUse))]
    public void Every_report_gets_exactly_the_texts_of_the_rules_it_meets_in_their_order(KeyUse use)
    {
        foreach (var report in EveryReport())
        {
            var result = KeyPolicy.Check(report, use);
            AssertTexts(ErrorsOf(use).Where(rule => rule.Holds(report)).Select(rule => rule.Text), result.Errors, use, report);
            AssertTexts(report.Notes.Concat(WarningsOf(use).Where(rule => rule.Holds(report)).Select(rule => rule.Text)), result.Warnings, use, report);
            Assert.Equal(result.Errors.Count == 0, result.Ok);
        }
    }

    [Theory]
    // use, can read, can trade, can withdraw, IP restricted
    [InlineData(KeyUse.Receive, true, false, false, null)]
    [InlineData(KeyUse.Receive, true, false, false, false)]
    [InlineData(KeyUse.Receive, true, false, false, true)]
    [InlineData(KeyUse.Trade, true, true, false, null)]
    [InlineData(KeyUse.Trade, true, true, false, false)]
    [InlineData(KeyUse.Trade, true, true, false, true)]
    [InlineData(KeyUse.Withdraw, true, false, true, true)]
    [InlineData(TradeAndWithdraw, true, true, true, true)]
    public void A_key_with_just_the_rights_of_its_use_passes_without_a_warning(KeyUse use, bool? read, bool? trade, bool? withdraw, bool? ip)
    {
        var result = KeyPolicy.Check(Report(read, trade, withdraw, ip), use);
        Assert.True(result.Ok);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [MemberData(nameof(EveryUse))]
    public void A_key_that_cannot_read_fails_for_every_use(KeyUse use)
    {
        // Every other right is as the use wants it, so reading is the only fault.
        var report = Report(read: false, trade: use.HasFlag(KeyUse.Trade), withdraw: use.HasFlag(KeyUse.Withdraw), ip: true);
        Assert.Equal(new[] { CannotRead }, KeyPolicy.Check(report, use).Errors.ToArray());
    }

    [Fact]
    public void A_right_the_use_needs_must_not_be_missing()
    {
        var cannotTrade = Report(read: true, trade: false, withdraw: true, ip: true);
        var cannotWithdraw = Report(read: true, trade: true, withdraw: false, ip: true);

        Assert.Equal(new[] { CannotTrade }, KeyPolicy.Check(cannotTrade, KeyUse.Trade).Errors.ToArray());
        Assert.Equal(new[] { CannotTrade }, KeyPolicy.Check(cannotTrade, TradeAndWithdraw).Errors.ToArray());
        Assert.Equal(new[] { CannotWithdraw }, KeyPolicy.Check(cannotWithdraw, KeyUse.Withdraw).Errors.ToArray());
        Assert.Equal(new[] { CannotWithdraw }, KeyPolicy.Check(cannotWithdraw, TradeAndWithdraw).Errors.ToArray());

        // A right the use has no need of may be missing.
        Assert.True(KeyPolicy.Check(cannotTrade, KeyUse.Receive).Ok);
        Assert.True(KeyPolicy.Check(cannotTrade, KeyUse.Withdraw).Ok);
        Assert.True(KeyPolicy.Check(cannotWithdraw, KeyUse.Receive).Ok);
        Assert.True(KeyPolicy.Check(cannotWithdraw, KeyUse.Trade).Ok);
    }

    [Fact]
    public void A_key_that_lacks_both_rights_fails_twice_where_both_are_needed()
    {
        var readOnly = Report(read: true, trade: false, withdraw: false, ip: true);
        Assert.Equal(new[] { CannotTrade, CannotWithdraw }, KeyPolicy.Check(readOnly, TradeAndWithdraw).Errors.ToArray());
    }

    [Theory]
    [InlineData(KeyUse.Receive, ReceiveKeyWithdrawsOpenly, ReceiveKeyWithdraws)]
    [InlineData(KeyUse.Trade, TradeKeyWithdrawsOpenly, TradeKeyWithdraws)]
    public void A_withdraw_right_the_use_does_not_need_is_only_tolerated_behind_an_ip_restriction(KeyUse use, string error, string warning)
    {
        var trades = use.HasFlag(KeyUse.Trade);

        // Not restricted, and not known to be restricted: both are refused, because the plugin cannot
        // tell the second from the first.
        Assert.Equal(new[] { error }, KeyPolicy.Check(Report(true, trades, withdraw: true, ip: false), use).Errors.ToArray());
        Assert.Equal(new[] { error }, KeyPolicy.Check(Report(true, trades, withdraw: true, ip: null), use).Errors.ToArray());

        var restricted = KeyPolicy.Check(Report(true, trades, withdraw: true, ip: true), use);
        Assert.True(restricted.Ok);
        Assert.Equal(new[] { warning }, restricted.Warnings.ToArray());
    }

    [Theory]
    [InlineData(KeyUse.Withdraw)]
    [InlineData(TradeAndWithdraw)]
    public void A_use_that_withdraws_needs_the_ip_restriction(KeyUse use)
    {
        var trades = use.HasFlag(KeyUse.Trade);

        Assert.Equal(new[] { NotIpRestricted }, KeyPolicy.Check(Report(true, trades, withdraw: true, ip: false), use).Errors.ToArray());

        // An exchange that does not say whether the key is restricted gets a warning, not an error.
        var notReported = KeyPolicy.Check(Report(true, trades, withdraw: true, ip: null), use);
        Assert.True(notReported.Ok);
        Assert.Equal(new[] { IpNotReported }, notReported.Warnings.ToArray());
    }

    [Fact]
    public void What_the_exchange_does_not_report_is_a_warning_and_never_an_error()
    {
        var nothingReported = new KeyPermissionReport();

        var receive = KeyPolicy.Check(nothingReported, KeyUse.Receive);
        Assert.True(receive.Ok);
        Assert.Equal(new[] { RightsNotReported }, receive.Warnings.ToArray());

        var trade = KeyPolicy.Check(nothingReported, KeyUse.Trade);
        Assert.True(trade.Ok);
        Assert.Equal(new[] { TradeNotReported, UnwantedWithdrawNotReported }, trade.Warnings.ToArray());

        var withdraw = KeyPolicy.Check(nothingReported, KeyUse.Withdraw);
        Assert.True(withdraw.Ok);
        Assert.Equal(new[] { IpNotReported, WithdrawNotReported }, withdraw.Warnings.ToArray());

        var both = KeyPolicy.Check(nothingReported, TradeAndWithdraw);
        Assert.True(both.Ok);
        Assert.Equal(new[] { TradeNotReported, WithdrawNotReported, IpNotReported }, both.Warnings.ToArray());
    }

    [Fact]
    public void A_trade_right_is_a_warning_only_where_the_use_does_not_trade()
    {
        var everyRight = Report(read: true, trade: true, withdraw: true, ip: true);

        Assert.Equal(new[] { ReceiveKeyWithdraws, ReceiveKeyTrades }, KeyPolicy.Check(everyRight, KeyUse.Receive).Warnings.ToArray());
        Assert.Equal(new[] { WithdrawKeyTrades }, KeyPolicy.Check(everyRight, KeyUse.Withdraw).Warnings.ToArray());
        Assert.Equal(new[] { TradeKeyWithdraws }, KeyPolicy.Check(everyRight, KeyUse.Trade).Warnings.ToArray());
        Assert.Empty(KeyPolicy.Check(everyRight, TradeAndWithdraw).Warnings);
    }

    [Theory]
    [MemberData(nameof(EveryUse))]
    public void The_notes_of_the_exchange_come_first_among_the_warnings(KeyUse use)
    {
        var report = new KeyPermissionReport { CanRead = false, Notes = ["First note.", "Second note."] };

        var result = KeyPolicy.Check(report, use);

        Assert.Equal(new[] { "First note.", "Second note." }, result.Warnings.Take(2).ToArray());
        Assert.True(result.Warnings.Count > 2);
        Assert.Equal(new[] { CannotRead }, result.Errors.ToArray());
    }

    [Fact]
    public void Receiving_is_part_of_every_use()
    {
        Assert.Equal(0, (int)KeyUse.Receive);
        Assert.Equal(1, (int)KeyUse.Trade);
        Assert.Equal(2, (int)KeyUse.Withdraw);
        Assert.Equal(KeyUse.Trade, KeyUse.Receive | KeyUse.Trade);
        Assert.Equal(KeyUse.Withdraw, KeyUse.Receive | KeyUse.Withdraw);
        Assert.Equal(TradeAndWithdraw, KeyUse.Receive | KeyUse.Trade | KeyUse.Withdraw);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(-1)]
    public void A_value_that_names_no_use_is_refused(int value)
    {
        // Such a value must not fall back to a weaker check, whatever the key can do.
        var readOnly = Report(read: true, trade: false, withdraw: false, ip: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => KeyPolicy.Check(readOnly, (KeyUse)value));
    }

    [Theory]
    [MemberData(nameof(EveryUse))]
    public void A_missing_report_is_refused(KeyUse use)
    {
        Assert.Throws<ArgumentNullException>(() => KeyPolicy.Check(null!, use));
    }
}
