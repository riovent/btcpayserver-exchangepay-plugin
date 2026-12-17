using System.Net;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The rules that several parts of the plugin share, each tried at the one place it is written: the scope
/// of a pause, the moment a form was read at, the word an address narrows a list with, whose value a
/// setting has, how a minimum deposit is written, and the signal that wakes a waiting loop.
/// </summary>
public sealed class SharedRulesTests
{
    /// <summary>Far more than anything here takes; a test that waits this long has failed.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // ---- The scope of a pause ----

    [Theory]
    [InlineData("binance:1f0c")]
    [InlineData("okx:main:sub")]
    [InlineData("account:")]
    [InlineData("store:s1")]
    [InlineData("A key with spaces")]
    [InlineData("")]
    public void The_scope_of_an_account_s_pause_names_that_account_and_no_other(string accountKey)
    {
        var scope = SettlementPauseData.AccountScope(accountKey);

        Assert.Equal("account:" + accountKey, scope);
        Assert.Equal(accountKey, SettlementPauseData.AccountKeyOf(scope));
    }

    [Theory]
    [InlineData("store:s1")]
    [InlineData("store:account:binance:1")]
    [InlineData("")]
    [InlineData("account")]
    [InlineData("binance:1f0c")]
    // The scopes are compared as they are written: one in other letters is no account's.
    [InlineData("ACCOUNT:binance:1")]
    [InlineData("Account:binance:1")]
    [InlineData(" account:binance:1")]
    public void A_scope_that_is_not_an_account_s_names_no_account(string scope)
    {
        Assert.Null(SettlementPauseData.AccountKeyOf(scope));
    }

    [Fact]
    public void The_scope_of_a_store_s_pause_is_no_account_s()
    {
        Assert.Equal("store:s1", SettlementPauseData.StoreScope("s1"));
        Assert.Null(SettlementPauseData.AccountKeyOf(SettlementPauseData.StoreScope("s1")));
        Assert.Null(SettlementPauseData.AccountKeyOf(SettlementPauseData.StoreScope("account:x")));
    }

    // ---- The moment a form says its page was read at ----

    [Theory]
    [InlineData(1L)]
    [InlineData(638_000_000_000_000_000L)]
    [InlineData(3_155_378_975_999_999_999L)]
    public void The_moment_a_form_names_is_that_moment(long ticks)
    {
        var seen = ExchangePayPageController.Seen(ticks);

        Assert.Equal(ticks, seen.UtcTicks);
        Assert.Equal(TimeSpan.Zero, seen.Offset);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    [InlineData(3_155_378_976_000_000_000L)]
    [InlineData(long.MaxValue)]
    public void A_form_that_names_no_moment_has_seen_nothing(long ticks)
    {
        // The earliest moment there is: whatever was written since counts as not seen, and nothing is thrown.
        Assert.Equal(DateTimeOffset.MinValue, ExchangePayPageController.Seen(ticks));
    }

    [Fact]
    public void The_last_moment_a_form_can_name_is_the_last_moment_there_is()
    {
        Assert.Equal(3_155_378_975_999_999_999L, DateTimeOffset.MaxValue.Ticks);
        Assert.Equal(DateTimeOffset.MaxValue, ExchangePayPageController.Seen(DateTimeOffset.MaxValue.Ticks));
    }

    // ---- The word an address narrows a list with ----

    public static TheoryData<string, string[]> WordLists => new()
    {
        { nameof(AccountStates), [.. AccountStates.All] },
        { nameof(AccountAssetStates), [.. AccountAssetStates.All] },
        { nameof(AssetStates), [.. AssetStates.All] },
        { nameof(NameKinds), [.. NameKinds.All] },
        { nameof(NameSources), [.. NameSources.All] },
        { nameof(OwnSettingKinds), [.. OwnSettingKinds.All] },
        { nameof(OwnSettingStates), [.. OwnSettingStates.All] }
    };

    private static string? Find(string list, string? value) => list switch
    {
        nameof(AccountStates) => AccountStates.Find(value),
        nameof(AccountAssetStates) => AccountAssetStates.Find(value),
        nameof(AssetStates) => AssetStates.Find(value),
        nameof(NameKinds) => NameKinds.Find(value),
        nameof(NameSources) => NameSources.Find(value),
        nameof(OwnSettingKinds) => OwnSettingKinds.Find(value),
        nameof(OwnSettingStates) => OwnSettingStates.Find(value),
        _ => throw new ArgumentOutOfRangeException(nameof(list), list, null)
    };

    /// <summary>What a list answers when an address names none of its words.</summary>
    private static string? Otherwise(string list) => list == nameof(NameKinds) ? NameKinds.Assets : null;

    [Theory]
    [MemberData(nameof(WordLists))]
    public void Every_word_of_a_list_is_found_however_the_address_writes_it(string list, string[] words)
    {
        Assert.NotEmpty(words);
        Assert.Equal(words.Length, words.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var word in words)
        {
            Assert.Equal(word, word.Trim().ToLowerInvariant());
            Assert.Equal(word, Find(list, word));
            Assert.Equal(word, Find(list, word.ToUpperInvariant()));
            Assert.Equal(word, Find(list, "  " + char.ToUpperInvariant(word[0]) + word[1..] + "\t"));
        }
    }

    [Theory]
    [MemberData(nameof(WordLists))]
    public void A_word_nobody_offered_narrows_nothing(string list, string[] words)
    {
        foreach (var unknown in new[] { null, "", "   ", "all", words[0] + "x", words[0][1..], words[0] + "," + words[^1], "<script>" })
            Assert.Equal(Otherwise(list), Find(list, unknown));
    }

    [Fact]
    public void The_word_of_a_list_is_the_list_s_own_spelling_and_the_first_that_fits()
    {
        string[] words = ["Open", "closed", "OPEN"];

        Assert.Equal("Open", ListWords.Named(words, "open"));
        Assert.Equal("Open", ListWords.Named(words, " OPEN "));
        Assert.Equal("closed", ListWords.Named(words, "Closed"));
        Assert.Null(ListWords.Named(words, "ope"));
        Assert.Null(ListWords.Named(words, null));
        Assert.Null(ListWords.Named([], "open"));
    }

    // ---- Whose value a setting has ----

    [Fact]
    public void A_setting_nothing_is_written_down_for_has_the_store_s_value()
    {
        Assert.Equal(SettingLayer.Store, SettingSources.Of(null, "Mode"));
        Assert.Equal(SettingLayer.Store, SettingSources.Of(new Dictionary<string, SettingLayer>(), "Mode"));
        Assert.Equal(SettingLayer.Store, SettingSources.Of(new Dictionary<string, SettingLayer> { ["Other"] = SettingLayer.Account }, "Mode"));
        // Settings nobody made effective for an account say the same of every key.
        Assert.Equal(SettingLayer.Store, new ExchangePayStoreSettings().SourceOf("Mode"));
        Assert.Equal(SettingLayer.Store, new SettlementSettings().SourceOf("Enabled"));
    }

    [Theory]
    [InlineData(SettingLayer.Store)]
    [InlineData(SettingLayer.Exchange)]
    [InlineData(SettingLayer.Account)]
    public void A_setting_has_the_value_of_the_layer_written_down_under_its_key(SettingLayer layer)
    {
        var sources = new Dictionary<string, SettingLayer>(StringComparer.Ordinal) { ["Mode"] = layer, ["mode"] = SettingLayer.Store };

        Assert.Equal(layer, SettingSources.Of(sources, "Mode"));
        Assert.Equal(layer, new SettlementSettings { Sources = sources }.SourceOf("Mode"));
        // A key is the key as it is written.
        Assert.Equal(SettingLayer.Store, SettingSources.Of(sources, "MODE"));
    }

    // ---- How a minimum deposit is written ----

    public static TheoryData<string, string> Minimums => new()
    {
        { "3", "3" },
        { "3.00", "3" },
        { "0.000001", "0.000001" },
        { "10.50", "10.5" },
        { "0", "0" },
        { "1000000", "1000000" },
        // More places than any chain has: written whole, not rounded to a figure the exchange never gave.
        { "0.0000000000000000001234", "0.0000000000000000001234" },
        { "0.0000000000000000005", "0.0000000000000000005" },
        { "0.1234567890123456789012345678", "0.1234567890123456789012345678" },
        { "79228162514264337593543950335", "79228162514264337593543950335" }
    };

    [Theory]
    [MemberData(nameof(Minimums))]
    public void The_checkout_writes_a_minimum_deposit_the_way_the_exchange_gave_it(string minimum, string written)
    {
        var min = decimal.Parse(minimum, System.Globalization.CultureInfo.InvariantCulture);
        var extension = new ExchangePayCheckoutModelExtension(new AssetDefinition("USDT", "Tether USD", 6, 6, UsdPegged: true));
        var details = new ExchangePayPromptDetails
        {
            Networks =
            [
                new PromptNetwork { Id = "tron", Name = "Tron (TRC20)", MinDeposit = min },
                new PromptNetwork { Id = "ton", Name = "TON", MemoRequired = true }
            ],
            NetworkId = "tron",
            Address = "T-address"
        };

        var data = extension.BuildData("invoice-1", details);

        var networks = Assert.IsType<JArray>(data["networks"]);
        Assert.Equal(written, networks[0]["minDeposit"]!.Value<string>());
        Assert.Null(networks[1]["minDeposit"]!.Value<string>());
        // The chosen network's minimum, from the list while the prompt names none of its own.
        Assert.Equal(written, data["selected"]!["minDeposit"]!.Value<string>());
        // The prompt's own minimum, once it has one: what held when the address was given.
        details.MinDeposit = 7.250m;
        Assert.Equal("7.25", extension.BuildData("invoice-1", details)["selected"]!["minDeposit"]!.Value<string>());
        Assert.Equal(written, ((JArray)extension.BuildData("invoice-1", details)["networks"]!)[0]["minDeposit"]!.Value<string>());
        details.NetworkId = "ton";
        details.MinDeposit = null;
        Assert.Null(extension.BuildData("invoice-1", details)["selected"]!["minDeposit"]!.Value<string>());
    }

    [Theory]
    [MemberData(nameof(Minimums))]
    public void The_asset_s_page_writes_a_minimum_deposit_the_same_way(string minimum, string written)
    {
        var min = decimal.Parse(minimum, System.Globalization.CultureInfo.InvariantCulture);
        var asset = new StoreAsset
        {
            Asset = new AssetDefinition("USDT", "Tether USD", 6, 6, UsdPegged: true),
            Offered =
            [
                new OfferedNetwork("tron", "Tron (TRC20)", ["Main"], min, false),
                new OfferedNetwork("ton", "TON", ["Main"], null, true)
            ]
        };

        var page = AssetViewModel.From("store-1", asset, AssetInput.From(asset), receivingAccounts: 1);

        Assert.Equal([written, null], page.Networks.Select(n => n.MinDeposit));
        Assert.Equal(written, Digits.Plain(min));
    }

    // ---- The signal that wakes a waiting loop ----

    [Fact]
    public async Task A_loop_nobody_woke_waits_its_time_out()
    {
        var signal = new WakeSignal();

        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(30), TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_signal_raised_before_the_loop_waits_wakes_it_at_once_and_only_once()
    {
        var signal = new WakeSignal();

        // However often it was raised meanwhile, there is one look to take.
        for (var i = 0; i < 5; i++)
            signal.Raise();

        Assert.True(await signal.WaitAsync(Patience, TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(30), TestContext.Current.CancellationToken));
        // And it can be raised again after it was taken.
        signal.Raise();
        Assert.True(await signal.WaitAsync(Patience, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_waiting_loop_is_woken_the_moment_the_signal_is_raised()
    {
        var signal = new WakeSignal();
        var waiting = signal.WaitAsync(Patience, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);

        signal.Raise();

        Assert.True(await waiting.WaitAsync(Patience, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Many_who_raise_the_signal_at_the_same_moment_wake_the_loop_once()
    {
        var signal = new WakeSignal();

        Parallel.For(0, 2000, _ => signal.Raise());

        Assert.True(await signal.WaitAsync(Patience, TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_loop_that_is_stopped_while_it_waits_is_told_so()
    {
        var signal = new WakeSignal();
        using var stop = new CancellationTokenSource();
        var waiting = signal.WaitAsync(Patience, stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        // The stop took no wake with it.
        signal.Raise();
        Assert.True(await signal.WaitAsync(Patience, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Two_signals_do_not_wake_each_other_s_loops()
    {
        var first = new WakeSignal();
        var second = new WakeSignal();

        first.Raise();

        Assert.False(second.WaitAsync(TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult());
        Assert.True(first.WaitAsync(TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult());
    }
}

/// <summary>
/// What an exchange's answer says about its patience, noted for the account apart from the work the answer
/// belongs to.
/// </summary>
public sealed class AccountBackoffTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Category = "Probe of the back-off";

    private static string NewKey() => "okx:" + Guid.NewGuid().ToString("N");

    private static ExchangeApiException Answer(HttpStatusCode? status, string? code = null, bool open = false) =>
        new(ExchangeKind.Okx, status, code, "The exchange's own words.", open);

    private async Task<ExchangeAccountLimitData?> RowAsync(string holdKey)
    {
        await using var db = database.CreateContext();
        return await db.ExchangeAccountLimits.AsNoTracking().SingleOrDefaultAsync(l => l.HoldKey == holdKey, TestContext.Current.CancellationToken);
    }

    private async Task<TimeSpan> WaitLeftAsync(string holdKey)
    {
        await using var db = database.CreateContext();
        var until = await AccountLimits.RateLimitedUntilAsync(db, holdKey, TestContext.Current.CancellationToken);
        Assert.NotNull(until);
        return until.Value - await db.NowAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A database nobody can reach.</summary>
    private sealed class NoDatabase : IDbContextFactory<ExchangePayDbContext>
    {
        public int Asked;

        public ExchangePayDbContext CreateDbContext()
        {
            Interlocked.Increment(ref Asked);
            throw new InvalidOperationException("The database at db.internal.example could not be reached.");
        }
    }

    [Theory]
    [InlineData(429)]
    // "Stop, or be banned": the same thing, said louder.
    [InlineData(418)]
    public async Task An_answer_that_says_too_many_requests_starts_the_wait_and_each_further_one_doubles_it(int status)
    {
        using var logs = new CapturedLogs();
        var logger = logs.CreateLogger(Category);
        var key = NewKey();

        await AccountBackoff.NoteFailureAsync(database.Factory, logger, key, Answer((HttpStatusCode)status, "50011"));

        var first = (await RowAsync(key))!;
        Assert.Equal(AccountLimits.FirstBackoff + AccountLimits.FirstBackoff, first.Backoff);
        Assert.InRange(await WaitLeftAsync(key), AccountLimits.FirstBackoff - TimeSpan.FromSeconds(30), AccountLimits.FirstBackoff);
        Assert.Null(first.HeldBy);

        await AccountBackoff.NoteFailureAsync(database.Factory, logger, key, Answer((HttpStatusCode)status));

        var second = (await RowAsync(key))!;
        Assert.Equal(4 * AccountLimits.FirstBackoff, second.Backoff);
        Assert.InRange(await WaitLeftAsync(key), 2 * AccountLimits.FirstBackoff - TimeSpan.FromSeconds(30), 2 * AccountLimits.FirstBackoff);
        // Never longer than the longest wait, however often the exchange says it.
        for (var i = 0; i < 6; i++)
            await AccountBackoff.NoteRateLimitedAsync(database.Factory, logger, key);
        Assert.Equal(AccountLimits.LongestBackoff, (await RowAsync(key))!.Backoff);
        Assert.InRange(await WaitLeftAsync(key), AccountLimits.LongestBackoff - TimeSpan.FromSeconds(30), AccountLimits.LongestBackoff);
        Assert.Empty(logs.Lines);
    }

    public static TheoryData<Exception> OtherFailures => new()
    {
        new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.BadRequest, "51000", "Parameter error."),
        new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "50111", "Invalid key."),
        new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Forbidden, null, "Forbidden."),
        new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.InternalServerError, null, "Try later.", outcomeUnknown: true),
        new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.ServiceUnavailable, "50001", "Service unavailable.", outcomeUnknown: true),
        new ExchangeApiException(ExchangeKind.Okx, null, null, "No answer.", outcomeUnknown: true),
        new HttpRequestException("Too many requests", null, HttpStatusCode.TooManyRequests),
        new TimeoutException("429"),
        new OperationCanceledException(),
        new InvalidOperationException("Too Many Requests")
    };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task Any_other_failure_says_nothing_about_the_exchange_s_patience(Exception failure)
    {
        using var logs = new CapturedLogs();
        var key = NewKey();
        var unreachable = new NoDatabase();

        await AccountBackoff.NoteFailureAsync(database.Factory, logs.CreateLogger(Category), key, failure);
        // It does not even ask for a connection.
        await AccountBackoff.NoteFailureAsync(unreachable, logs.CreateLogger(Category), key, failure);

        Assert.Null(await RowAsync(key));
        Assert.Equal(0, unreachable.Asked);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task An_answered_request_makes_the_next_wait_the_first_wait_again_and_ends_no_wait_that_runs()
    {
        using var logs = new CapturedLogs();
        var logger = logs.CreateLogger(Category);
        var key = NewKey();
        var other = NewKey();
        for (var i = 0; i < 3; i++)
        {
            await AccountBackoff.NoteRateLimitedAsync(database.Factory, logger, key);
            await AccountBackoff.NoteRateLimitedAsync(database.Factory, logger, other);
        }
        var before = (await RowAsync(key))!;
        Assert.Equal(8 * AccountLimits.FirstBackoff, before.Backoff);

        await AccountBackoff.NoteAnsweredAsync(database.Factory, logger, key);

        var after = (await RowAsync(key))!;
        Assert.Equal(AccountLimits.FirstBackoff, after.Backoff);
        // The exchange asked for this pause; one answer that came through meanwhile does not end it.
        Assert.Equal(before.RateLimitedUntil, after.RateLimitedUntil);
        // Another account's patience is its own.
        Assert.Equal(8 * AccountLimits.FirstBackoff, (await RowAsync(other))!.Backoff);
        // And the next "too many requests" waits the first wait.
        await AccountBackoff.NoteRateLimitedAsync(database.Factory, logger, key);
        Assert.Equal(2 * AccountLimits.FirstBackoff, (await RowAsync(key))!.Backoff);
        Assert.InRange(await WaitLeftAsync(key), AccountLimits.FirstBackoff - TimeSpan.FromSeconds(30), AccountLimits.FirstBackoff);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task An_answered_request_of_an_account_nothing_was_noted_for_writes_nothing()
    {
        using var logs = new CapturedLogs();
        var key = NewKey();

        await AccountBackoff.NoteAnsweredAsync(database.Factory, logs.CreateLogger(Category), key);

        Assert.Null(await RowAsync(key));
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task The_note_is_written_apart_from_the_work_it_is_about()
    {
        using var logs = new CapturedLogs();
        var key = NewKey();
        var held = NewKey();

        // The caller is in the middle of its own transaction, and gives it up afterwards.
        await using (var db = database.CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await AccountLimits.EnsureAsync(db, held, TestContext.Current.CancellationToken);
            await AccountBackoff.NoteRateLimitedAsync(database.Factory, logs.CreateLogger(Category), key);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        Assert.Null(await RowAsync(held));
        Assert.NotNull((await RowAsync(key))!.RateLimitedUntil);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task A_note_that_cannot_be_written_fails_nothing_and_is_logged_under_the_caller_s_name()
    {
        using var logs = new CapturedLogs();
        var logger = logs.CreateLogger(Category);
        var unreachable = new NoDatabase();
        var key = NewKey();

        await AccountBackoff.NoteRateLimitedAsync(unreachable, logger, key);
        await AccountBackoff.NoteFailureAsync(unreachable, logger, key, Answer(HttpStatusCode.TooManyRequests));
        await AccountBackoff.NoteAnsweredAsync(unreachable, logger, key);

        Assert.Equal(3, unreachable.Asked);
        Assert.Equal(
            [
                $"The back-off of {key} could not be written.",
                $"The back-off of {key} could not be written.",
                $"The back-off of {key} could not be reset."
            ],
            logs.Lines.Select(l => l.Message));
        Assert.All(logs.Lines, line =>
        {
            Assert.Equal((Category, LogLevel.Warning), (line.Category, line.Level));
            Assert.Equal([key], line.Arguments);
            Assert.Contains(nameof(InvalidOperationException), line.Exception, StringComparison.Ordinal);
        });
        Assert.Null(await RowAsync(key));
    }
}
