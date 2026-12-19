using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The rules behind the lights of the store's exchange accounts in BTCPay Server's menu: how an account
/// stands by what the server noted on it, which light that is, which lines and accounts the menu has
/// room for, and the words behind every light. Nothing here asks a database.
/// </summary>
public sealed class WalletsMenuRulesTests
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A receiving account nothing is wrong with: read at noon, with one network payers can pay on.</summary>
    private static AccountSigns Working => new()
    {
        Enabled = true, Role = AccountRole.Receive, CatalogueAt = Noon, LastReadAt = Noon, Open = 1
    };

    private static (AccountState State, MenuLight Light) Of(AccountSigns signs)
    {
        var state = AccountHealth.Of(signs);
        return (state, AccountHealth.LightOf(state));
    }

    // ---- How an account stands ------------------------------------------------------------------------

    [Fact]
    public void An_account_payers_can_pay_on_and_nothing_is_noted_against_is_green()
    {
        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(Working));
        // Also with a network that is closed beside the open one: the account works.
        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(Working with { Closed = 3 }));
        // And before any deposit was ever read on it.
        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(Working with { LastReadAt = null }));
    }

    [Fact]
    public void An_account_the_store_switched_off_is_grey_whatever_else_is_noted_on_it()
    {
        var off = Working with
        {
            Enabled = false, AuthFailedAt = Noon, MoneyKeyRefusedAt = Noon, HasError = true, LastErrorAt = Noon.AddHours(1),
            BackgroundFailures = 5, BackgroundFailedAt = Noon.AddHours(1), Open = 0, Closed = 2
        };

        Assert.Equal((AccountState.SwitchedOff, MenuLight.Off), Of(off));
    }

    [Fact]
    public void A_refused_key_is_red_and_comes_before_everything_the_exchange_s_answers_say()
    {
        var refused = Working with
        {
            AuthFailedAt = Noon, MoneyKeyRefusedAt = Noon, HasError = true, LastErrorAt = Noon.AddHours(1),
            BackgroundFailures = 5, BackgroundFailedAt = Noon.AddHours(1), Open = 0
        };

        Assert.Equal((AccountState.KeyRefused, MenuLight.Trouble), Of(refused));
        // The key that was refused when money was to be moved comes next.
        Assert.Equal((AccountState.MoneyKeyRefused, MenuLight.Trouble), Of(refused with { AuthFailedAt = null }));
        Assert.Equal((AccountState.MoneyKeyRefused, MenuLight.Trouble), Of(Working with { MoneyKeyRefusedAt = Noon }));
    }

    [Fact]
    public void A_call_that_failed_is_red_while_no_call_has_worked_since()
    {
        // No read of deposits ever worked, and one failed.
        Assert.Equal((AccountState.CallsFail, MenuLight.Trouble), Of(Working with { HasError = true, LastErrorAt = Noon, LastReadAt = null, CatalogueAt = null }));
        // An error without a time is taken at its word.
        Assert.Equal((AccountState.CallsFail, MenuLight.Trouble), Of(Working with { HasError = true, LastErrorAt = null }));
        // The last read that worked is long ago.
        var failing = Working with { HasError = true, LastErrorAt = Noon + AccountHealth.Grace };
        Assert.Equal((AccountState.CallsFail, MenuLight.Trouble), Of(failing));
        // It comes before what the server's own reads of the list say, and before what payers can do.
        Assert.Equal(AccountState.CallsFail, AccountHealth.Of(failing with { BackgroundFailures = 4, BackgroundFailedAt = Noon.AddHours(2), Open = 0, Closed = 2 }));
    }

    [Fact]
    public void One_call_that_failed_right_after_one_that_worked_is_no_trouble_yet()
    {
        var justFailed = Working with { HasError = true, LastErrorAt = Noon + AccountHealth.Grace - TimeSpan.FromSeconds(1) };

        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(justFailed));
        Assert.Equal(TimeSpan.FromMinutes(3), AccountHealth.Grace);
    }

    [Fact]
    public void An_error_from_before_the_last_full_read_of_the_account_s_list_is_old_news()
    {
        var failed = Working with { HasError = true, LastErrorAt = Noon.AddHours(1), LastReadAt = null };

        // The exchange answered the account's key after the error.
        Assert.Equal(AccountState.Fine, AccountHealth.Of(failed with { CatalogueAt = Noon.AddHours(1).AddSeconds(1) }));
        // Not before it, and not at the very same moment.
        Assert.Equal(AccountState.CallsFail, AccountHealth.Of(failed with { CatalogueAt = Noon.AddHours(1) }));
        Assert.Equal(AccountState.CallsFail, AccountHealth.Of(failed with { CatalogueAt = Noon }));
    }

    [Fact]
    public void The_server_s_own_reads_of_the_list_are_trouble_from_the_second_failure_in_a_row()
    {
        var once = Working with { BackgroundFailures = 1, BackgroundFailedAt = Noon.AddMinutes(30) };

        Assert.Equal(2, AccountHealth.SilentAfter);
        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(once));
        Assert.Equal((AccountState.ExchangeSilent, MenuLight.Trouble), Of(once with { BackgroundFailures = 2, BackgroundFailedAt = Noon.AddHours(1) }));
        Assert.Equal(AccountState.ExchangeSilent, AccountHealth.Of(once with { BackgroundFailures = 7, BackgroundFailedAt = Noon.AddHours(9) }));
        // It comes before what payers can do with the account.
        Assert.Equal(AccountState.ExchangeSilent, AccountHealth.Of(once with { BackgroundFailures = 2, BackgroundFailedAt = Noon.AddHours(1), Open = 0, Closed = 1 }));
        // A list that was never read and reads that fail: the reads are the news.
        Assert.Equal(AccountState.ExchangeSilent, AccountHealth.Of(once with { BackgroundFailures = 2, BackgroundFailedAt = Noon.AddHours(1), CatalogueAt = null, Open = 0 }));
    }

    [Fact]
    public void A_full_read_that_worked_after_the_server_s_failed_ones_makes_them_old_news()
    {
        // Somebody pressed "read again" on the account's page, and the exchange answered. The server's own
        // count of failures ends only with its own next read.
        var silent = Working with { BackgroundFailures = 3, BackgroundFailedAt = Noon.AddHours(2) };

        Assert.Equal(AccountState.ExchangeSilent, AccountHealth.Of(silent with { CatalogueAt = Noon.AddHours(2) }));
        Assert.Equal(AccountState.Fine, AccountHealth.Of(silent with { CatalogueAt = Noon.AddHours(2).AddSeconds(1) }));
    }

    [Fact]
    public void A_receiving_account_nobody_can_pay_on_says_why()
    {
        var none = Working with { Open = 0 };

        // The store uses networks of it, and the exchange has closed them all: somebody has to look.
        Assert.Equal((AccountState.DepositsClosed, MenuLight.Trouble), Of(none with { Closed = 2 }));
        // Nothing is wrong with the other two: the account is not in use yet.
        Assert.Equal((AccountState.NothingToPay, MenuLight.Off), Of(none));
        Assert.Equal((AccountState.ListNotRead, MenuLight.Off), Of(none with { CatalogueAt = null }));
    }

    [Fact]
    public void A_main_account_has_no_networks_for_payers_and_is_green_without_them()
    {
        var main = Working with { Role = AccountRole.Main, Open = 0, Closed = 0 };

        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(main));
        Assert.Equal((AccountState.Fine, MenuLight.Fine), Of(main with { CatalogueAt = null, LastReadAt = null }));
        // What is noted against it counts as on every account.
        Assert.Equal(AccountState.KeyRefused, AccountHealth.Of(main with { AuthFailedAt = Noon }));
        Assert.Equal(AccountState.SwitchedOff, AccountHealth.Of(main with { Enabled = false }));
    }

    [Theory]
    [InlineData(AccountState.Fine, MenuLight.Fine, "enabled")]
    [InlineData(AccountState.SwitchedOff, MenuLight.Off, "pending")]
    [InlineData(AccountState.ListNotRead, MenuLight.Off, "pending")]
    [InlineData(AccountState.NothingToPay, MenuLight.Off, "pending")]
    [InlineData(AccountState.KeyRefused, MenuLight.Trouble, "disabled")]
    [InlineData(AccountState.MoneyKeyRefused, MenuLight.Trouble, "disabled")]
    [InlineData(AccountState.CallsFail, MenuLight.Trouble, "disabled")]
    [InlineData(AccountState.ExchangeSilent, MenuLight.Trouble, "disabled")]
    [InlineData(AccountState.DepositsClosed, MenuLight.Trouble, "disabled")]
    public void Every_state_has_one_of_the_three_lights_of_BTCPay_Server_s_menu(AccountState state, MenuLight light, string style)
    {
        Assert.Equal(light, AccountHealth.LightOf(state));
        // BTCPay Server's own names: "enabled" is its green dot, "pending" its grey one, "disabled" its red one.
        Assert.Equal(style, MenuTexts.StyleOf(light));
        // The list above is the whole list.
        Assert.Equal(9, Enum.GetValues<AccountState>().Length);
    }

    // ---- The lines of an account ----------------------------------------------------------------------

    private static MenuLine Line(string network, MenuLineState state, string asset = "USDT") => new(asset, network, "Network " + network, state);

    [Theory]
    [InlineData(MenuLineState.Open, MenuLight.Fine, true)]
    [InlineData(MenuLineState.DepositsClosed, MenuLight.Trouble, true)]
    [InlineData(MenuLineState.KeyRefused, MenuLight.Trouble, true)]
    [InlineData(MenuLineState.NotChosen, MenuLight.Off, false)]
    [InlineData(MenuLineState.AccountOff, MenuLight.Off, false)]
    public void A_line_is_green_when_payers_can_pay_on_it_red_when_the_store_uses_it_and_they_can_not_and_grey_otherwise(
        MenuLineState state, MenuLight light, bool used)
    {
        var line = Line("tron", state);

        Assert.Equal((light, used), (line.Light, line.Used));
        Assert.Equal(5, Enum.GetValues<MenuLineState>().Length);
    }

    private static readonly AssetDefinition Tether = new("USDT", "Tether USD", 6, 6, UsdPegged: true);

    /// <summary>What an account lists for USDT on a network.</summary>
    private static AssetNetwork Listed(string network, string chain, string? name = null) =>
        new() { Asset = "USDT", Chain = chain, NetworkId = network, ChainName = name };

    /// <summary>A store that accepts USDT, on the networks named or on every network.</summary>
    private static StoreAsset[] Takes(params string[] networks) =>
        [new StoreAsset { Asset = Tether, Configured = true, Accepted = true, Limit = networks.Length == 0 ? null : networks }];

    [Fact]
    public void A_network_the_plugin_does_not_know_is_called_what_the_exchange_calls_it_and_stands_after_the_known_ones_by_name()
    {
        AssetNetwork[] listed =
        [
            Listed("zz-made-up", "ZZ", "Alpha Net"),
            Listed("aa-made-up", "AA", "Zeta Net"),
            Listed("mm-made-up", "Middle"),
            Listed("tron", "TRX", "Some Other Name")
        ];

        var lines = MenuLines.Of(listed, Takes(), NameBook.BuiltIn, enabled: true, keyRefused: false);

        // The exchange's name where it gives one, else its code; a network the plugin knows keeps the plugin's name.
        Assert.Equal(
        [
            ("tron", NameBook.BuiltIn.Network("tron")),
            ("zz-made-up", "Alpha Net"),
            ("mm-made-up", "Middle"),
            ("aa-made-up", "Zeta Net")
        ], lines.Select(line => (line.NetworkId, line.NetworkName)));
        Assert.NotEqual("Some Other Name", lines[0].NetworkName);
        Assert.All(lines, line => Assert.Equal(("USDT", MenuLineState.Open), (line.Asset, line.State)));
    }

    [Fact]
    public void A_network_the_store_does_not_use_is_grey_also_at_an_account_whose_key_was_refused()
    {
        AssetNetwork[] listed = [Listed("tron", "TRX"), Listed("bsc", "BSC")];

        var refused = MenuLines.Of(listed, Takes("tron"), NameBook.BuiltIn, enabled: true, keyRefused: true)
            .ToDictionary(line => line.NetworkId, line => line.State);
        var off = MenuLines.Of(listed, Takes("tron"), NameBook.BuiltIn, enabled: false, keyRefused: true)
            .ToDictionary(line => line.NetworkId, line => line.State);

        // The refused key keeps payers from the network the store uses; the other one was never theirs.
        Assert.Equal((MenuLineState.KeyRefused, MenuLineState.NotChosen), (refused["tron"], refused["bsc"]));
        // And an account that is switched off says that before anything else.
        Assert.Equal((MenuLineState.AccountOff, MenuLineState.AccountOff), (off["tron"], off["bsc"]));
    }

    [Fact]
    public void Lines_that_fit_are_shown_as_they_came()
    {
        MenuLine[] lines = [Line("a", MenuLineState.NotChosen), Line("b", MenuLineState.Open), Line("c", MenuLineState.DepositsClosed)];

        Assert.Same(lines, MenuLines.Fitting(lines, 3));
        Assert.Same(lines, MenuLines.Fitting(lines, 8));
    }

    [Fact]
    public void Where_an_account_has_more_lines_than_fit_what_is_wrong_stays_and_what_the_store_does_not_use_goes_first()
    {
        MenuLine[] lines =
        [
            Line("a", MenuLineState.NotChosen), Line("b", MenuLineState.NotChosen), Line("c", MenuLineState.Open),
            Line("d", MenuLineState.NotChosen), Line("e", MenuLineState.Open), Line("f", MenuLineState.DepositsClosed),
            Line("g", MenuLineState.Open), Line("h", MenuLineState.DepositsClosed)
        ];

        // The order the lines came in is kept, whichever stay.
        Assert.Equal(["a", "b", "c", "e", "f", "g", "h"], MenuLines.Fitting(lines, 7).Select(l => l.NetworkId));
        Assert.Equal(["c", "e", "f", "g", "h"], MenuLines.Fitting(lines, 5).Select(l => l.NetworkId));
        // Fewer places than lines the store uses: the open ones go before the closed ones do.
        Assert.Equal(["c", "f", "h"], MenuLines.Fitting(lines, 3).Select(l => l.NetworkId));
        Assert.Equal(["f", "h"], MenuLines.Fitting(lines, 2).Select(l => l.NetworkId));
    }

    private static MenuAccount Account(string id, AccountState state = AccountState.Fine, int open = 1, int closed = 0,
        AccountRole role = AccountRole.Receive, IReadOnlyList<MenuLine>? lines = null, int failures = 0) => new()
    {
        Id = id, Label = "Account " + id, ExchangeName = "An exchange", Role = role, State = state, Open = open, Closed = closed,
        BackgroundFailures = failures, Lines = lines ?? [], LinesInAll = lines?.Count ?? 0
    };

    [Fact]
    public void Under_a_green_account_stand_the_networks_that_are_closed_and_at_most_three_of_them()
    {
        MenuLine[] lines =
        [
            Line("a", MenuLineState.Open), Line("b", MenuLineState.DepositsClosed), Line("c", MenuLineState.NotChosen),
            Line("d", MenuLineState.DepositsClosed), Line("e", MenuLineState.DepositsClosed), Line("f", MenuLineState.DepositsClosed),
            Line("g", MenuLineState.DepositsClosed)
        ];
        var green = Account("1", open: 1, closed: 5, lines: lines);

        Assert.Equal(3, WalletsMenuViewModel.MostClosedLines);
        Assert.Equal(["b", "d", "e"], green.ClosedLines.Select(l => l.NetworkId));
        Assert.Equal(2, green.ClosedLeftOut);
        // With one closed network there is nothing to count beside it.
        var one = Account("2", open: 1, closed: 1, lines: [lines[0], lines[1]]);
        Assert.Equal(["b"], one.ClosedLines.Select(l => l.NetworkId));
        Assert.Equal(0, one.ClosedLeftOut);
        // And nothing stands under an account without a closed network.
        Assert.Empty(Account("3", lines: [lines[0], lines[2]]).ClosedLines);
    }

    [Theory]
    [InlineData(AccountState.DepositsClosed)]
    [InlineData(AccountState.KeyRefused)]
    [InlineData(AccountState.CallsFail)]
    [InlineData(AccountState.SwitchedOff)]
    public void An_account_whose_own_light_is_not_green_says_by_itself_what_is_wrong(AccountState state)
    {
        var account = Account("1", state, open: 0, closed: 2, lines: [Line("a", MenuLineState.DepositsClosed), Line("b", MenuLineState.DepositsClosed)]);

        Assert.Empty(account.ClosedLines);
        Assert.Equal(0, account.ClosedLeftOut);
    }

    // ---- The accounts the menu has room for -----------------------------------------------------------

    private static WalletsMenuViewModel Menu(params MenuAccount[] accounts) => new() { StoreId = "store", Accounts = accounts };

    private static MenuAccount[] Ten(Func<int, AccountState> state) =>
        Enumerable.Range(0, 10).Select(i => Account(i.ToString(), state(i))).ToArray();

    [Fact]
    public void A_store_with_up_to_eight_accounts_has_them_all_in_the_menu()
    {
        var menu = Menu(Enumerable.Range(0, 8).Select(i => Account(i.ToString(), i == 7 ? AccountState.KeyRefused : AccountState.Fine)).ToArray());

        Assert.Equal(8, WalletsMenuViewModel.MostAccounts);
        var shown = menu.Shown(null);
        Assert.Same(menu.Accounts, shown);
        Assert.Null(menu.Rest(shown));
        Assert.Null(Menu().Rest(Menu().Shown(null)));
    }

    [Fact]
    public void Of_more_accounts_than_fit_the_ones_in_trouble_stay_in_sight_in_the_store_s_order()
    {
        var menu = Menu(Ten(i => i is 8 or 9 ? AccountState.KeyRefused : AccountState.Fine));

        var shown = menu.Shown(null);

        Assert.Equal(["0", "1", "2", "3", "4", "5", "8", "9"], shown.Select(a => a.Id));
        // What is left out works, and the line for it says so with its light.
        Assert.Equal(new MenuRest(10, MenuLight.Fine), menu.Rest(shown));
    }

    [Fact]
    public void The_account_whose_page_is_open_is_always_among_the_ones_shown()
    {
        var menu = Menu(Ten(i => i == 8 ? AccountState.CallsFail : AccountState.Fine));

        Assert.Equal(["0", "1", "2", "3", "4", "5", "8", "9"], menu.Shown("9").Select(a => a.Id));
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6", "8"], menu.Shown(null).Select(a => a.Id));
        // An id the store has no account for opens nothing.
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6", "8"], menu.Shown("somebody else's").Select(a => a.Id));
        // The open account keeps its line also when more accounts are in trouble than fit.
        var troubled = Menu(Ten(i => i == 9 ? AccountState.Fine : AccountState.KeyRefused));
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6", "9"], troubled.Shown("9").Select(a => a.Id));
    }

    [Fact]
    public void The_line_for_the_accounts_that_are_not_shown_is_red_when_one_of_them_is_in_trouble()
    {
        var troubled = Menu(Ten(_ => AccountState.KeyRefused));
        var unused = Menu(Ten(i => i < 8 ? AccountState.Fine : AccountState.SwitchedOff));
        var mixed = Menu(Ten(i => i < 8 ? AccountState.KeyRefused : i == 8 ? AccountState.SwitchedOff : AccountState.Fine));

        Assert.Equal(new MenuRest(10, MenuLight.Trouble), troubled.Rest(troubled.Shown(null)));
        Assert.Equal(new MenuRest(10, MenuLight.Off), unused.Rest(unused.Shown(null)));
        Assert.Equal(new MenuRest(10, MenuLight.Fine), mixed.Rest(mixed.Shown(null)));
        // One account in trouble among the ones left out is enough for red.
        var eleven = Menu(Enumerable.Range(0, 11).Select(i => Account(i.ToString(), i < 9 ? AccountState.KeyRefused : AccountState.Fine)).ToArray());
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6", "7"], eleven.Shown(null).Select(a => a.Id));
        Assert.Equal(new MenuRest(11, MenuLight.Trouble), eleven.Rest(eleven.Shown(null)));
    }

    // ---- The words behind a light ---------------------------------------------------------------------

    private static string Said(MenuWords words) => string.Format(System.Globalization.CultureInfo.InvariantCulture, words.Text, words.Arguments);

    [Fact]
    public void Every_state_of_an_account_has_a_sentence_of_its_own()
    {
        var sentences = Enum.GetValues<AccountState>()
            .ToDictionary(state => state, state => Said(MenuTexts.Of(Account("1", state, open: 2, closed: 0, failures: 3))));

        Assert.Equal(sentences.Count, sentences.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("No trouble. Networks payers can pay on here: 2.", sentences[AccountState.Fine]);
        Assert.Equal("Switched off.", sentences[AccountState.SwitchedOff]);
        Assert.Equal("Its key does not work: the exchange refused it, or the stored key can't be read on this server. Check the key and enter it again on the account's page.", sentences[AccountState.KeyRefused]);
        Assert.Equal("The exchange refused its key when money was to be moved. Check what the key may do, then test it.", sentences[AccountState.MoneyKeyRefused]);
        Assert.Equal("A call to the exchange failed, and no read of the account has worked since.", sentences[AccountState.CallsFail]);
        Assert.Equal("Its assets and networks could not be read the last 3 times.", sentences[AccountState.ExchangeSilent]);
        Assert.Equal("The exchange takes no deposits now on any network the store uses here.", sentences[AccountState.DepositsClosed]);
        Assert.Equal("Its assets and networks have not been read yet.", sentences[AccountState.ListNotRead]);
        Assert.Equal("Nothing can be paid here yet: the store accepts nothing this account takes.", sentences[AccountState.NothingToPay]);
    }

    [Fact]
    public void A_green_account_says_how_many_networks_are_open_and_how_many_are_closed()
    {
        Assert.Equal("No trouble. Networks payers can pay on here: 4. Closed at the exchange now: 2.", Said(MenuTexts.Of(Account("1", open: 4, closed: 2))));
        Assert.Equal("No trouble. Networks payers can pay on here: 1.", Said(MenuTexts.Of(Account("1", open: 1))));
        // A main account has none of either.
        Assert.Equal("No trouble. A main account only receives transfers.", Said(MenuTexts.Of(Account("1", open: 0, role: AccountRole.Main))));
    }

    [Fact]
    public void Every_state_of_a_line_has_a_sentence_of_its_own()
    {
        var sentences = Enum.GetValues<MenuLineState>().ToDictionary(state => state, state => Said(MenuTexts.Of(new MenuLine("USDT", "tron", "Tron (TRC20)", state))));

        Assert.Equal(sentences.Count, sentences.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("Payers can pay USDT on Tron (TRC20) here.", sentences[MenuLineState.Open]);
        Assert.Equal("The exchange takes no USDT deposits on Tron (TRC20) now.", sentences[MenuLineState.DepositsClosed]);
        Assert.Equal("Payers are not sent here: the exchange refused the account's key.", sentences[MenuLineState.KeyRefused]);
        Assert.Equal("The store does not accept USDT on Tron (TRC20).", sentences[MenuLineState.NotChosen]);
        Assert.Equal("Payers are not sent here: the account is switched off.", sentences[MenuLineState.AccountOff]);
    }

    [Fact]
    public void What_is_not_shown_has_its_words_too()
    {
        Assert.Equal("The exchange takes no deposits now on one more network the store uses here.", Said(MenuTexts.OfClosedLeftOut(1)));
        Assert.Equal("The exchange takes no deposits now on 4 more networks the store uses here.", Said(MenuTexts.OfClosedLeftOut(4)));
        Assert.Equal("An account that is not shown here is in trouble.", Said(MenuTexts.Of(new MenuRest(12, MenuLight.Trouble))));
        Assert.Equal("No trouble with the accounts that are not shown here.", Said(MenuTexts.Of(new MenuRest(12, MenuLight.Fine))));
        Assert.Equal("The accounts that are not shown here are not in use.", Said(MenuTexts.Of(new MenuRest(12, MenuLight.Off))));
    }
}
