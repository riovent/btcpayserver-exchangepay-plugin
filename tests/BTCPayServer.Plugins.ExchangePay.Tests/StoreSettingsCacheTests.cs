using System.Data.Common;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the settings service keeps in memory: used for half a minute without a look at the database,
/// replaced at once by a save in the same process, and never put back by a read that began before that save.
/// </summary>
public sealed class StoreSettingsCacheTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settings-cache";

    private static IEnumerable<SentStatement> OnSettings(IReadOnlyList<SentStatement> sent) =>
        sent.Where(s => s.Text.Contains("\"StoreSettings\"", StringComparison.Ordinal));

    [Fact]
    public async Task Within_its_lifetime_what_is_kept_is_used_without_a_look_at_the_database()
    {
        var recording = new RecordingDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        recording.Clear();

        for (var i = 0; i < 5; i++)
        {
            host.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(20, (await host.Settings.GetAsync(Store)).PollSeconds);
            Assert.Equal(20, (await host.Settings.GetForAccountAsync(Store, "binance", null)).PollSeconds);
        }
        Assert.Empty(OnSettings(recording.Sent));

        // Half a minute after the save the database is asked once, and that answer is kept again.
        host.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(20, (await host.Settings.GetAsync(Store)).PollSeconds);
        Assert.Equal(20, (await host.Settings.GetAsync(Store)).PollSeconds);
        Assert.Single(OnSettings(recording.Sent));
    }

    [Fact]
    public async Task What_another_server_process_saved_is_seen_after_half_a_minute_at_the_latest()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);

        await other.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        Assert.Equal(45, (await other.Settings.GetAsync(Store)).PollSeconds);

        // Nobody told this process: it goes on with what it has, for less than half a minute.
        host.Advance(StoreSettingsService.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(20, (await host.Settings.GetAsync(Store)).PollSeconds);
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(45, (await host.Settings.GetAsync(Store)).PollSeconds);
        Assert.Equal(45, (await host.Settings.GetForAccountAsync(Store, "binance", null)).PollSeconds);
    }

    [Fact]
    public async Task A_save_in_this_process_is_seen_at_once_and_starts_the_half_minute_anew()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        host.Advance(StoreSettingsService.Lifetime - TimeSpan.FromSeconds(1));

        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 25);
        Assert.Equal(25, (await host.Settings.GetAsync(Store)).PollSeconds);

        // The other process saves right after: this one keeps its own save for the whole time again.
        await other.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        host.Advance(StoreSettingsService.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(25, (await host.Settings.GetAsync(Store)).PollSeconds);
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(45, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    [Fact]
    public async Task What_was_kept_at_a_time_that_has_not_come_yet_is_not_used()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        await other.SaveSettingsAsync(Store, s => s.PollSeconds = 45);

        // The server's clock was set back.
        host.Time.Now -= TimeSpan.FromHours(1);

        Assert.Equal(45, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    [Fact]
    public async Task Whoever_listens_is_told_when_a_look_finds_what_another_server_process_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        var told = new List<string>();
        host.Settings.Changed += told.Add;

        // A look that finds the same settings tells nobody.
        host.Advance(StoreSettingsService.Lifetime);
        await host.Settings.GetAsync(Store);
        Assert.Empty(told);

        await other.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        Assert.Empty(told);
        host.Advance(StoreSettingsService.Lifetime);
        await host.Settings.GetAsync(Store);
        await host.Settings.GetAsync(Store);

        Assert.Equal([Store], told);
    }

    [Fact]
    public async Task The_names_of_a_store_follow_what_another_server_process_saved()
    {
        await using var host = await TestHost.CreateAsync(database);
        var other = host.Fork();
        await host.AddAccountAsync(Store);
        Assert.Equal("Tether USD", (await host.Names.GetAsync(Store)).Asset("USDT"));

        Assert.Empty(await other.Settings.ChangeNamesAsync(Store, names => names.Assets["USDT"] = "Dollar"));

        // The settings are looked at again after half a minute; the names built from them go with them.
        host.Advance(StoreSettingsService.Lifetime);
        await host.Settings.GetAsync(Store);
        Assert.Equal("Dollar", (await host.Names.GetAsync(Store)).Asset("USDT"));
    }

    [Fact]
    public async Task A_read_that_began_before_a_save_does_not_put_the_older_settings_back()
    {
        var pausing = new PausingDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(pausing));
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        host.Advance(StoreSettingsService.Lifetime);

        // The read has its answer from the database, the older settings, and is held up before it keeps it.
        var held = pausing.HoldNextRead();
        var reading = Task.Run(() => host.Settings.GetAsync(Store), TestContext.Current.CancellationToken);
        await held.Reached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 25);
        held.Release();

        // Whoever asked before the save may get either; nobody who asks after it gets the older ones.
        Assert.Contains((await reading).PollSeconds, new[] { 20, 25 });
        Assert.Equal(25, (await host.Settings.GetAsync(Store)).PollSeconds);
        host.Advance(StoreSettingsService.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(25, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    [Fact]
    public async Task A_read_that_began_before_the_settings_were_forgotten_is_not_kept()
    {
        var pausing = new PausingDatabase(database);
        await using var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(pausing));
        var other = host.Fork();
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        host.Advance(StoreSettingsService.Lifetime);

        var held = pausing.HoldNextRead();
        var reading = Task.Run(() => host.Settings.GetAsync(Store), TestContext.Current.CancellationToken);
        await held.Reached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Something else changed the row, and this process is told to forget what it has.
        await other.SaveSettingsAsync(Store, s => s.PollSeconds = 45);
        host.Settings.Invalidate(Store);
        held.Release();

        Assert.Equal(20, (await reading).PollSeconds);
        Assert.Equal(45, (await host.Settings.GetAsync(Store)).PollSeconds);
    }

    /// <summary>The test database, where a test can hold up the next read of the settings after its answer came.</summary>
    private sealed class PausingDatabase : IDbContextFactory<ExchangePayDbContext>
    {
        private readonly DbContextOptions<ExchangePayDbContext> _options;
        private readonly Pauser _pauser = new();

        public PausingDatabase(TestDatabase database)
        {
            var options = new DbContextOptionsBuilder<ExchangePayDbContext>();
            options.UseBTCPayServerDatabase(database.ConnectionString, ExchangePayConstants.MigrationsHistoryTable);
            options.AddInterceptors(_pauser);
            _options = options.Options;
        }

        public ExchangePayDbContext CreateDbContext() => new(_options);

        public Hold HoldNextRead()
        {
            var hold = new Hold();
            _pauser.Next = hold;
            return hold;
        }

        public sealed class Hold
        {
            private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Done when the database has answered the read and the read waits.</summary>
            public Task Reached => _reached.Task;

            public void Release() => _released.TrySetResult();

            public Task WaitAsync()
            {
                _reached.TrySetResult();
                return _released.Task;
            }
        }

        private sealed class Pauser : DbCommandInterceptor
        {
            private Hold? _next;

            public Hold Next
            {
                set => Volatile.Write(ref _next, value);
            }

            public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
                DbDataReader result, CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("\"StoreSettings\"", StringComparison.Ordinal) &&
                    !command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal) &&
                    Interlocked.Exchange(ref _next, null) is { } hold)
                    await hold.WaitAsync();
                return result;
            }
        }
    }
}
