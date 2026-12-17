using System.Data;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The assets and networks of an account are a row of their own, and the parsed list is kept in memory
/// with the number of that row. What is asserted here is what the checkout relies on: a list is read and
/// parsed once, a write in any server process is seen by the very next ask, and nothing of a list that
/// changed or went is ever handed out again.
/// </summary>
public sealed class AccountCataloguesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-catalogues";
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private static readonly AssetNetwork Tron = new() { Asset = "USDT", Chain = "TRX", NetworkId = "tron" };
    private static readonly AssetNetwork Ethereum = new() { Asset = "USDT", Chain = "ETH", NetworkId = "ethereum" };
    private static readonly AssetNetwork Bitcoin = new() { Asset = "BTC", Chain = "BTC", NetworkId = "bitcoin" };

    private sealed record World(TestHost Host, RecordingDatabase Recording) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    /// <summary>A server whose every statement to the database is noted.</summary>
    private async Task<World> WorldAsync()
    {
        var recording = new RecordingDatabase(database);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        return new World(host, recording);
    }

    private static IReadOnlyList<SentStatement> OnLists(RecordingDatabase recording) =>
        recording.Sent.Where(s => s.Text.Contains("\"AccountCatalogues\"", StringComparison.Ordinal)).ToArray();

    /// <summary>True for a statement that reads a list itself, not only the number of its row.</summary>
    private static bool ReadsList(SentStatement statement) => statement.Text.Contains("\"Networks\"", StringComparison.Ordinal);

    private async Task<long> StampAsync(string accountId) =>
        await database.ScalarAsync<long>($"SELECT \"Stamp\" FROM \"{Schema}\".\"AccountCatalogues\" WHERE \"AccountId\" = '{accountId}'");

    private async Task<long> RowsAsync(string accountId) =>
        await database.ScalarAsync<long>($"SELECT count(*) FROM \"{Schema}\".\"AccountCatalogues\" WHERE \"AccountId\" = '{accountId}'");

    /// <summary>
    /// Many more accounts with a list each, copied from one account by the database itself: every column
    /// of the copy is the original's, apart from what tells accounts apart.
    /// </summary>
    private async Task<string[]> CopiesAsync(string ofAccountId, int count)
    {
        var s = $"\"{Schema}\"";
        await database.ExecuteAsync(
            $"INSERT INTO {s}.\"Accounts\" SELECT (jsonb_populate_record(a, jsonb_build_object(" +
            "'Id', 'copy-' || lpad(g::text, 5, '0'), 'AccountKey', 'binance:copy-' || g, 'AccountUid', 'copy-' || g, 'WebhookToken', NULL))).* " +
            $"FROM {s}.\"Accounts\" a, generate_series(1, {count}) g WHERE a.\"Id\" = '{ofAccountId}'; " +
            $"INSERT INTO {s}.\"AccountCatalogues\" (\"AccountId\", \"Networks\", \"Stamp\") " +
            $"SELECT a.\"Id\", c.\"Networks\", 1 FROM {s}.\"Accounts\" a, {s}.\"AccountCatalogues\" c " +
            $"WHERE a.\"Id\" LIKE 'copy-%' AND c.\"AccountId\" = '{ofAccountId}'; " +
            $"ANALYZE {s}.\"Accounts\"; ANALYZE {s}.\"AccountCatalogues\";");
        return Enumerable.Range(1, count).Select(g => $"copy-{g:D5}").ToArray();
    }

    // ---- One list, read once -------------------------------------------------------------------

    [Fact]
    public async Task A_list_is_read_and_parsed_once_and_after_that_only_the_number_of_its_row_is_asked()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        // A server process that has not asked yet.
        var server = world.Host.Fork();
        Assert.Equal(0, server.Catalogues.KeptCount);
        world.Recording.Clear();

        var first = await server.Catalogues.OfAsync(account.Id);

        Assert.Equal(["tron", "ethereum"], first.Select(n => n.NetworkId));
        var read = Assert.Single(OnLists(world.Recording));
        Assert.True(ReadsList(read), read.Text);
        Assert.Equal(1, server.Catalogues.KeptCount);

        world.Recording.Clear();
        for (var i = 0; i < 5; i++)
            Assert.Same(first, await server.Catalogues.OfAsync(account.Id));

        // Five asks, five short questions, and the list itself not once.
        var asked = OnLists(world.Recording);
        Assert.Equal(5, asked.Count);
        Assert.DoesNotContain(asked, ReadsList);
        Assert.Equal(5, world.Recording.Sent.Count);
    }

    [Fact]
    public async Task A_write_in_another_server_process_is_seen_by_the_very_next_ask()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var other = world.Host.Fork();
        var before = await world.Host.Catalogues.OfAsync(account.Id);
        Assert.Same(before, await world.Host.Catalogues.OfAsync(account.Id));
        Assert.Equal(1L, await StampAsync(account.Id));

        // The exchange takes one more network, and the other process is the one that reads it.
        account.Exchange.Offer("USDT", "bsc", "BSC");
        Assert.Null(await other.CatalogueReader.ReadAsync(account.Id));

        Assert.Equal(2L, await StampAsync(account.Id));
        world.Recording.Clear();
        var after = await world.Host.Catalogues.OfAsync(account.Id);
        Assert.Equal(["tron", "ethereum", "bsc"], after.Select(n => n.NetworkId));
        // The number is asked, it is another one, the list is read: two questions, and one from then on.
        Assert.Equal([false, true], OnLists(world.Recording).Select(ReadsList));
        world.Recording.Clear();
        Assert.Same(after, await world.Host.Catalogues.OfAsync(account.Id));
        Assert.Equal([false], OnLists(world.Recording).Select(ReadsList));
        // What was handed out before is still what it was: nobody's list changes under them.
        Assert.Equal(["tron", "ethereum"], before.Select(n => n.NetworkId));
    }

    [Fact]
    public async Task Every_write_makes_the_number_of_the_row_one_higher_whoever_writes()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        Assert.Equal(1L, await StampAsync(account.Id));

        await using (var db = database.CreateContext())
        {
            Assert.True(await AccountCatalogues.WriteAsync(db, account.Id, [Tron]));
            Assert.Equal(2L, await StampAsync(account.Id));
            // The same list again is a write all the same.
            Assert.True(await AccountCatalogues.WriteAsync(db, account.Id, [Tron]));
            Assert.Equal(3L, await StampAsync(account.Id));
        }
        Assert.Null(await world.Host.CatalogueReader.ReadAsync(account.Id));
        Assert.Equal(4L, await StampAsync(account.Id));
        Assert.Null(await world.Host.CatalogueReader.ReadInBackgroundAsync(account.Id));
        Assert.Equal(5L, await StampAsync(account.Id));
        Assert.Null(await world.Host.CatalogueReader.ReadAssetAsync(account.Id, "USDT"));
        Assert.Equal(6L, await StampAsync(account.Id));
        Assert.Equal(1L, await RowsAsync(account.Id));
        Assert.Equal(["tron", "ethereum"], (await world.Host.Catalogues.OfAsync(account.Id)).Select(n => n.NetworkId));
    }

    [Fact]
    public async Task A_read_that_fails_writes_no_list_and_leaves_the_number_as_it_was()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var kept = await world.Host.Catalogues.OfAsync(account.Id);

        account.Exchange.NetworksError = new HttpRequestException("the exchange does not answer");
        Assert.NotNull(await world.Host.CatalogueReader.ReadAsync(account.Id));

        Assert.Equal(1L, await StampAsync(account.Id));
        Assert.Same(kept, await world.Host.Catalogues.OfAsync(account.Id));
    }

    // ---- Several lists -------------------------------------------------------------------------

    [Fact]
    public async Task The_lists_of_several_accounts_cost_two_questions_at_most_and_every_account_asked_for_has_an_entry()
    {
        await using var world = await WorldAsync();
        var one = await world.Host.AddAccountAsync(Store);
        var two = await world.Host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX"));
        var three = await world.Host.AddAccountAsync(Store, configure: e => e.Offer("BTC", "bitcoin", "BTC"));
        string[] ids = [one.Id, two.Id, three.Id, "nobody"];
        var server = world.Host.Fork();
        world.Recording.Clear();

        // Nothing is in memory: one question for all the lists.
        var first = await server.Catalogues.OfAsync(ids);
        Assert.Equal([true], OnLists(world.Recording).Select(ReadsList));
        Assert.Equal(ids.Order(StringComparer.Ordinal), first.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["tron", "ethereum"], first[one.Id].Select(n => n.NetworkId));
        Assert.Equal(["tron"], first[two.Id].Select(n => n.NetworkId));
        Assert.Equal(["bitcoin"], first[three.Id].Select(n => n.NetworkId));
        Assert.Empty(first["nobody"]);
        Assert.Equal(3, server.Catalogues.KeptCount);

        // Everything is in memory: one question for the numbers. (The account that has no row is asked
        // about again, as an account whose list was never read.)
        world.Recording.Clear();
        var second = await server.Catalogues.OfAsync(ids.Take(3));
        Assert.Equal([false], OnLists(world.Recording).Select(ReadsList));
        Assert.All(ids.Take(3), id => Assert.Same(first[id], second[id]));

        // One of them changed: the numbers, and then that one list and no other.
        await using (var db = database.CreateContext())
            Assert.True(await AccountCatalogues.WriteAsync(db, two.Id, [Tron, Ethereum]));
        world.Recording.Clear();
        var third = await server.Catalogues.OfAsync(ids.Take(3));
        var asked = OnLists(world.Recording);
        Assert.Equal([false, true], asked.Select(ReadsList));
        Assert.DoesNotContain(asked[1].Parameters, p => p.Value is string[] several && several.Length > 1);
        Assert.Same(first[one.Id], third[one.Id]);
        Assert.Same(first[three.Id], third[three.Id]);
        Assert.Equal(["tron", "ethereum"], third[two.Id].Select(n => n.NetworkId));
        Assert.Equal(2, world.Recording.Sent.Count);
    }

    [Fact]
    public async Task Asking_for_the_lists_of_no_account_asks_the_database_nothing()
    {
        await using var world = await WorldAsync();
        world.Recording.Clear();

        Assert.Empty(await world.Host.Catalogues.OfAsync([]));
        await using (var db = world.Recording.CreateDbContext())
            Assert.Empty(await world.Host.Catalogues.OfAsync(db, []));

        Assert.Empty(world.Recording.Sent);
    }

    [Fact]
    public async Task An_account_named_twice_is_asked_about_once()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);

        var lists = await world.Host.Catalogues.OfAsync([account.Id, account.Id]);

        Assert.Equal([account.Id], lists.Keys);
    }

    // ---- What is kept, and for how long --------------------------------------------------------

    [Fact]
    public async Task A_transaction_that_began_before_a_write_reads_the_list_of_before_and_the_newer_one_stays_in_memory()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        await using var old = database.CreateContext();
        await old.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await old.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            // What the transaction sees is fixed by its first question.
            Assert.Equal(1, await old.Accounts.CountAsync());

            await using (var db = database.CreateContext())
                Assert.True(await AccountCatalogues.WriteAsync(db, account.Id, [Bitcoin]));
            var newest = await world.Host.Catalogues.OfAsync(account.Id);
            Assert.Equal(["bitcoin"], newest.Select(n => n.NetworkId));

            // Asked on the old transaction's connection: the list as that transaction sees it.
            Assert.Equal(["tron", "ethereum"], (await world.Host.Catalogues.OfAsync(old, account.Id)).Select(n => n.NetworkId));
            Assert.Equal(["tron", "ethereum"], (await AccountCatalogues.ReadAsync(old, account.Id)).Select(n => n.NetworkId));

            // Everybody else still gets the newest one, from memory.
            world.Recording.Clear();
            Assert.Same(newest, await world.Host.Catalogues.OfAsync(account.Id));
            Assert.Equal([false], OnLists(world.Recording).Select(ReadsList));
            await transaction.CommitAsync();
        });
    }

    [Fact]
    public async Task The_list_goes_with_its_account_out_of_the_database_and_out_of_memory()
    {
        await using var world = await WorldAsync();
        var stays = await world.Host.AddAccountAsync(Store);
        var goes = await world.Host.AddAccountAsync(Store);
        Assert.NotEmpty(await world.Host.Catalogues.OfAsync(goes.Id));
        Assert.NotEmpty(await world.Host.Catalogues.OfAsync(stays.Id));
        Assert.Equal(2, world.Host.Catalogues.KeptCount);

        Assert.True((await world.Host.Accounts.DeleteAsync(Store, goes.Id)).Ok);

        Assert.Equal(0L, await RowsAsync(goes.Id));
        Assert.Equal(1L, await RowsAsync(stays.Id));
        Assert.Empty(await world.Host.Catalogues.OfAsync(goes.Id));
        Assert.Equal(1, world.Host.Catalogues.KeptCount);
        Assert.NotEmpty(await world.Host.Catalogues.OfAsync(stays.Id));
    }

    [Fact]
    public async Task Nothing_is_written_for_an_account_that_does_not_exist()
    {
        await using var world = await WorldAsync();
        await using var db = database.CreateContext();

        Assert.False(await AccountCatalogues.WriteAsync(db, "nobody", [Tron]));

        Assert.Equal(0L, await RowsAsync("nobody"));
        Assert.Empty(await AccountCatalogues.ReadAsync(db, "nobody"));
        Assert.Empty(await world.Host.Catalogues.OfAsync("nobody"));
        Assert.Equal(0, world.Host.Catalogues.KeptCount);
    }

    [Fact]
    public async Task An_empty_list_is_a_list_that_was_stored()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        await using (var db = database.CreateContext())
            Assert.True(await AccountCatalogues.WriteAsync(db, account.Id, []));

        Assert.Empty(await world.Host.Catalogues.OfAsync(account.Id));

        Assert.Equal("[]", await database.ScalarAsync<string>(
            $"SELECT \"Networks\"::text FROM \"{Schema}\".\"AccountCatalogues\" WHERE \"AccountId\" = '{account.Id}'"));
        Assert.Equal(1, world.Host.Catalogues.KeptCount);
    }

    [Fact]
    public async Task No_more_lists_than_the_most_are_kept_and_the_ones_asked_for_longest_ago_are_let_go_first()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var copies = await CopiesAsync(account.Id, AccountCatalogues.MostKept + 40);
        var server = world.Host.Fork();

        // One list is asked for first, then all the others up to the most that are kept.
        var oldest = copies[0];
        Assert.NotEmpty(await server.Catalogues.OfAsync(oldest));
        var filled = await server.Catalogues.OfAsync(copies.Take(AccountCatalogues.MostKept - 1));
        Assert.All(filled.Values, list => Assert.Equal(["tron", "ethereum"], list.Select(n => n.NetworkId)));
        Assert.Equal(AccountCatalogues.MostKept - 1, server.Catalogues.KeptCount);
        // And one of them once more, as the last.
        var newest = copies[100];
        Assert.Same(filled[newest], await server.Catalogues.OfAsync(newest));

        // Forty more do not fit.
        var more = await server.Catalogues.OfAsync(copies.Skip(AccountCatalogues.MostKept - 1));
        Assert.Equal(41, more.Count);
        Assert.All(more.Values, list => Assert.Equal(["tron", "ethereum"], list.Select(n => n.NetworkId)));
        Assert.InRange(server.Catalogues.KeptCount, AccountCatalogues.MostKept * 3 / 4, AccountCatalogues.MostKept);

        // The one asked for last is still in memory, the one asked for first is read again.
        world.Recording.Clear();
        Assert.Same(filled[newest], await server.Catalogues.OfAsync(newest));
        Assert.Equal([false], OnLists(world.Recording).Select(ReadsList));
        world.Recording.Clear();
        Assert.Equal(["tron", "ethereum"], (await server.Catalogues.OfAsync(oldest)).Select(n => n.NetworkId));
        Assert.Equal([true], OnLists(world.Recording).Select(ReadsList));
    }

    [Fact]
    public void The_list_that_is_handed_to_everyone_cannot_be_changed_by_anyone()
    {
        var list = AccountCatalogues.Parse(AccountCatalogues.Serialize([Tron, Ethereum]));

        Assert.Equal([Tron, Ethereum], list);
        var writable = Assert.IsAssignableFrom<IList<AssetNetwork>>(list);
        Assert.True(writable.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => writable.Add(Bitcoin));
        Assert.Throws<NotSupportedException>(() => writable[0] = Bitcoin);
        Assert.Throws<NotSupportedException>(() => writable.Clear());
        Assert.Equal([Tron, Ethereum], list);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[{\"asset\":")]
    [InlineData("not a list")]
    public void A_stored_text_that_holds_no_list_is_the_empty_list(string? stored) =>
        Assert.Empty(AccountCatalogues.Parse(stored));

    // ---- What the busy paths cost --------------------------------------------------------------

    [Fact]
    public async Task A_checkout_reads_the_ids_of_the_receiving_accounts_and_the_numbers_of_their_lists_and_nothing_else()
    {
        await using var world = await WorldAsync();
        var first = await world.Host.AddAccountAsync(Store);
        var second = await world.Host.AddAccountAsync(Store, configure: e => e.Offer("BTC", "bitcoin", "BTC"));
        await world.Host.AddAccountAsync(Store, enabled: false);
        await world.Host.AddAccountAsync(Store, role: AccountRole.Main);
        await world.Host.AddAccountAsync("another-store");
        var server = world.Host.Fork();

        // The first checkout after a start reads the lists.
        world.Recording.Clear();
        var cold = await server.Accounts.GetReceivingCataloguesAsync(Store);
        Assert.Equal(2, cold.Count);
        Assert.Equal(["tron", "ethereum"], cold[0].Select(n => n.NetworkId));
        Assert.Equal(["bitcoin"], cold[1].Select(n => n.NetworkId));
        Assert.Equal(2, world.Recording.Sent.Count);
        Assert.Equal([true], OnLists(world.Recording).Select(ReadsList));

        // Every one after it: which accounts, and are their lists still the ones in memory.
        world.Recording.Clear();
        for (var i = 0; i < 3; i++)
        {
            var warm = await server.Accounts.GetReceivingCataloguesAsync(Store);
            Assert.Same(cold[0], warm[0]);
            Assert.Same(cold[1], warm[1]);
        }
        var sent = world.Recording.Sent;
        Assert.Equal(6, sent.Count);
        Assert.DoesNotContain(sent, ReadsList);
        // Nothing of an account but its id leaves the database: not its key, not its settings.
        Assert.DoesNotContain(sent, s => s.Text.Contains("\"Credentials\"", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, s => s.Text.Contains("\"Label\"", StringComparison.Ordinal));
        Assert.Equal(3, OnLists(world.Recording).Count);
        _ = (first, second);
    }

    [Fact]
    public async Task The_accounts_an_invoice_can_be_sent_to_come_with_their_lists_in_the_order_they_are_tried()
    {
        await using var world = await WorldAsync();
        var first = await world.Host.AddAccountAsync(Store);
        var second = await world.Host.AddAccountAsync(Store, configure: e => e.Offer("BTC", "bitcoin", "BTC"));
        await world.Host.AddAccountAsync(Store, enabled: false);
        await world.Host.Catalogues.OfAsync([first.Id, second.Id]);

        world.Recording.Clear();
        var receiving = await world.Host.Accounts.GetReceivingAccountsAsync(Store);

        Assert.Equal([first.Id, second.Id], receiving.Select(r => r.Account.Id));
        Assert.Equal(["tron", "ethereum"], receiving[0].Catalogue.Select(n => n.NetworkId));
        Assert.Equal(["bitcoin"], receiving[1].Catalogue.Select(n => n.NetworkId));
        // The rows of the accounts, and the numbers of their lists.
        Assert.Equal(2, world.Recording.Sent.Count);
        Assert.Equal([false], OnLists(world.Recording).Select(ReadsList));
    }

    [Fact]
    public async Task The_accounts_page_reads_the_accounts_and_the_numbers_of_their_lists()
    {
        await using var world = await WorldAsync();
        var first = await world.Host.AddAccountAsync(Store);
        var second = await world.Host.AddAccountAsync(Store, configure: e => e.Offer("BTC", "bitcoin", "BTC"));
        var cold = await world.Host.Accounts.ListAsync(Store);

        world.Recording.Clear();
        var listed = await world.Host.Accounts.ListAsync(Store);
        var one = await world.Host.Accounts.GetAsync(Store, second.Id);

        Assert.Equal([first.Id, second.Id], listed.Select(a => a.Id));
        Assert.Same(cold[0].Catalogue, listed[0].Catalogue);
        Assert.Equal(["bitcoin"], one!.Catalogue.Select(n => n.NetworkId));
        Assert.Same(listed[1].Catalogue, one.Catalogue);
        Assert.Equal([false, false], OnLists(world.Recording).Select(ReadsList));
    }

    [Fact]
    public async Task Both_questions_about_lists_find_their_rows_by_the_key_among_many_accounts()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var copies = await CopiesAsync(account.Id, 20_000);
        var server = world.Host.Fork();
        string[] asked = [account.Id, copies[7], copies[9_000], copies[19_999]];

        world.Recording.Clear();
        await server.Catalogues.OfAsync(asked);
        await server.Catalogues.OfAsync(asked);
        await server.Catalogues.OfAsync(copies[5]);
        await server.Catalogues.OfAsync(copies[5]);
        await using (var db = world.Recording.CreateDbContext())
            await AccountCatalogues.ReadAsync(db, copies[6]);

        var plans = await world.Recording.PlansAsync();
        Assert.Equal(5, plans.Count);
        Assert.Equal(3, plans.Count(p => ReadsList(p.Statement)));
        Assert.All(plans, p =>
        {
            Assert.True(p.Uses("PK_AccountCatalogues"), p.ToString());
            Assert.False(p.ReadsAllOf("AccountCatalogues"), p.ToString());
        });
    }

    // ---- The read from the exchange ------------------------------------------------------------

    [Fact]
    public async Task A_read_whose_account_was_removed_while_the_exchange_was_asked_stores_nothing_and_says_so()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeNetworks = async _ =>
        {
            asked.TrySetResult();
            await answer.Task;
        };
        var stored = new List<string>();
        world.Host.CatalogueReader.Stored += stored.Add;

        var read = world.Host.CatalogueReader.ReadAsync(account.Id);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True((await world.Host.Accounts.DeleteAsync(Store, account.Id)).Ok);
        answer.SetResult();

        Assert.Equal(CatalogueReader.AccountGoneText, await read.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0L, await RowsAsync(account.Id));
        Assert.Empty(stored);
        Assert.Equal(CatalogueReader.AccountGoneText, await world.Host.CatalogueReader.ReadAsync(account.Id));
        Assert.Equal(CatalogueReader.AccountGoneText, await world.Host.CatalogueReader.ReadAssetAsync(account.Id, "USDT"));
    }

    [Fact]
    public async Task Whoever_listens_is_told_the_store_each_time_a_list_was_stored_and_not_when_a_read_failed()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        var stored = new List<string>();
        world.Host.CatalogueReader.Stored += stored.Add;

        Assert.Null(await world.Host.CatalogueReader.ReadAsync(account.Id));
        Assert.Null(await world.Host.CatalogueReader.ReadInBackgroundAsync(account.Id));
        Assert.Null(await world.Host.CatalogueReader.ReadAssetAsync(account.Id, "USDT"));
        Assert.Equal([Store, Store, Store], stored);

        account.Exchange.NetworksError = new HttpRequestException("the exchange does not answer");
        Assert.NotNull(await world.Host.CatalogueReader.ReadAsync(account.Id));
        Assert.NotNull(await world.Host.CatalogueReader.ReadInBackgroundAsync(account.Id));
        Assert.Equal(3, stored.Count);
    }

    [Fact]
    public async Task A_read_of_one_asset_keeps_what_is_stored_about_every_other_asset()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store,
            configure: e => e.Offer("USDT", "tron", "TRX").Offer("BTC", "bitcoin", "BTC"));
        var readAt = (await world.Host.AccountRowAsync(account.Id)).CatalogueAt;
        // The exchange changes both assets; it is asked about one.
        account.Exchange.Offer("USDT", "ethereum", "ETH").Offer("BTC", "lightning", "LN");
        world.Host.Advance(TimeSpan.FromMinutes(5));

        Assert.Null(await world.Host.CatalogueReader.ReadAssetAsync(account.Id, "USDT"));

        var list = await world.Host.Catalogues.OfAsync(account.Id);
        Assert.Equal(["bitcoin"], list.Where(n => n.Asset == "BTC").Select(n => n.NetworkId));
        Assert.Equal(["tron", "ethereum"], list.Where(n => n.Asset == "USDT").Select(n => n.NetworkId));
        // The age of the list is the age of its last full read.
        Assert.Equal(readAt, (await world.Host.AccountRowAsync(account.Id)).CatalogueAt);
        Assert.Equal(2L, await StampAsync(account.Id));
    }

    [Fact]
    public async Task A_full_read_that_works_takes_its_own_older_note_away_and_dates_the_list()
    {
        await using var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store);
        account.Exchange.NetworksError = new HttpRequestException("the exchange does not answer");
        Assert.NotNull(await world.Host.CatalogueReader.ReadAsync(account.Id));
        var failed = await world.Host.AccountRowAsync(account.Id);
        Assert.StartsWith(CatalogueReader.ErrorPrefix, failed.LastError);
        Assert.Equal(TestHost.Start, failed.CatalogueAt);

        account.Exchange.NetworksError = null;
        account.Exchange.Offer("USDT", "bsc", "BSC");
        world.Host.Advance(TimeSpan.FromMinutes(7));
        Assert.Null(await world.Host.CatalogueReader.ReadAsync(account.Id));

        var row = await world.Host.AccountRowAsync(account.Id);
        Assert.Equal((null, null, world.Host.Now), (row.LastError, row.LastErrorAt, row.CatalogueAt));
        Assert.Equal(["tron", "ethereum", "bsc"], (await world.Host.Catalogues.OfAsync(account.Id)).Select(n => n.NetworkId));
    }
}
