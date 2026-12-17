using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Reservations and deposits are kept for good, so the tables only grow. What the plugin asks the
/// database again and again, every two seconds at the busiest, must therefore not cost more the longer a
/// server has run, and neither must a new invoice or a look at what waits. These tests fill both tables
/// with history, let the periodic work run once, open the pages and take an invoice through its life,
/// and ask PostgreSQL how it runs each statement that was sent: which of them may go through a whole
/// table is said here, statement by statement.
/// </summary>
public sealed class QueryPlanTests(QueryPlanTests.Database database) : IClassFixture<QueryPlanTests.Database>
{
    /// <summary>The database of this class, and the plans once they were worked out: every test asks about the same pass.</summary>
    public sealed class Database : TestDatabase
    {
        internal Task<Recorded>? Recorded { get; set; }
    }

    /// <summary>How PostgreSQL runs what each part of the pass sent.</summary>
    /// <param name="Lists">The deposits page, by the list it showed.</param>
    /// <param name="Narrowed">The deposits page with a filter, by the list and the filter (<see cref="Narrowed"/>).</param>
    /// <param name="Deposit">The page of one deposit, by the deposit's id at the exchange.</param>
    internal sealed record Recorded(
        IReadOnlyList<QueryPlan> Overview,
        IReadOnlyList<QueryPlan> Settings,
        IReadOnlyDictionary<string, IReadOnlyList<QueryPlan>> Lists,
        IReadOnlyDictionary<(string List, string By), IReadOnlyList<QueryPlan>> Narrowed,
        IReadOnlyDictionary<string, IReadOnlyList<QueryPlan>> Deposit,
        IReadOnlyList<QueryPlan> Periodic,
        IReadOnlyList<QueryPlan> Invoice);

    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string Store = "store-plans";
    /// <summary>Enough that going through a table costs far more than looking up a few rows of it.</summary>
    private const int History = 20_000;
    /// <summary>One in this many of the history's reservations and credited deposits belongs to the store under test.</summary>
    private const int Stores = 5;
    /// <summary>One in this many moments of the history also left a deposit nobody owns.</summary>
    private const int StrayEvery = 10;
    /// <summary>One in this many moments of the history left such a deposit that no person set aside.</summary>
    private const int UndecidedEvery = 100;
    /// <summary>The assets of the history, in turn.</summary>
    private static readonly string[] HistoryAssets = ["USDT", "USDC", "BTC", "ETH"];

    // ---- What runs without anybody asking --------------------------------------------------------

    [Fact]
    public async Task The_periodic_work_never_goes_through_all_reservations_or_all_deposits()
    {
        var plans = (await RecordedAsync()).Periodic;

        // Not a test of nothing: the work did ask about both tables, many times.
        Assert.True(plans.Count(p => p.Touches("Reservations")) >= 6, "Too few statements about reservations were seen.");
        Assert.True(plans.Count(p => p.Touches("Deposits")) >= 4, "Too few statements about deposits were seen.");
        AssertNoneReadsAll(plans);
    }

    [Fact]
    public async Task The_watchers_look_for_claims_reads_the_held_ones_and_the_open_late_windows_only()
    {
        var plans = (await RecordedAsync()).Periodic;

        var look = Assert.Single(plans, p => p.Statement.Text.Contains("GROUP BY") && p.Touches("Reservations") &&
                                             p.Statement.Text.Contains("\"LateUntil\" >"));
        Assert.True(look.Uses("IX_Reservations_LateUntil"), look.ToString());
        Assert.False(look.ReadsAllOf("Reservations"), look.ToString());
    }

    [Fact]
    public async Task Whose_reading_times_hold_for_an_account_is_asked_of_the_claims_that_are_held_or_can_still_be_paid_late()
    {
        var plans = (await RecordedAsync()).Periodic;

        // Each store, exchange and account can have reading times of its own, so the watcher asks which
        // stores and accounts stand behind an exchange account: every two seconds, like its look for claims.
        var holders = Assert.Single(plans, p => p.Touches("Reservations") && p.Statement.Text.Contains("SELECT DISTINCT") &&
                                                p.Statement.Text.Contains("\"AccountId\""));
        Assert.False(holders.ReadsAllOf("Reservations"), holders.ToString());
        // The claims whose late window is open come from the index over the windows; the held ones from
        // an index that holds only those.
        Assert.True(holders.Uses("IX_Reservations_LateUntil"), holders.ToString());
        Assert.Contains(holders.Steps, step => step.Index is { } index && index != "IX_Reservations_LateUntil");
    }

    [Fact]
    public async Task The_claims_that_are_due_come_from_the_index_over_the_release_times_of_held_claims_page_after_page()
    {
        var plans = (await RecordedAsync()).Periodic;

        var pages = plans.Where(p => p.Touches("Reservations") && p.Statement.Text.Contains("\"ReleaseAt\" <=") &&
                                     p.Statement.Text.Contains("LIMIT")).ToArray();
        // The first page of the releaser's run, the first page of the run that ends the start-up check,
        // and a page that follows another.
        Assert.Equal(3, pages.Length);
        Assert.Single(pages, p => p.Statement.Text.Contains("\"ReleaseAt\" >="));
        Assert.All(pages, page =>
        {
            Assert.True(page.Uses("IX_Reservations_ReleaseAt"), page.ToString());
            Assert.False(page.ReadsAllOf("Reservations"), page.ToString());
        });
    }

    [Fact]
    public async Task The_list_of_unfinished_deposits_comes_from_the_index_that_holds_only_those()
    {
        var plans = (await RecordedAsync()).Periodic;

        var list = Assert.Single(plans, p => p.Touches("Deposits") && p.Statement.Text.Contains("GROUP BY"));
        Assert.True(list.Uses(ExchangePayDbContext.UnfinishedIndex), list.ToString());
    }

    [Fact]
    public async Task The_list_of_deposits_without_a_payment_comes_from_the_index_that_holds_only_those()
    {
        var plans = (await RecordedAsync()).Periodic;

        var list = Assert.Single(plans, p => p.Touches("Deposits") && p.Statement.Text.Contains("\"PaymentId\" IS NULL") &&
                                             !p.Statement.Text.Contains("\"SettlementCounted\"") &&
                                             p.Statement.Text.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));
        Assert.True(list.Uses(ExchangePayDbContext.PaymentOwedIndex), list.ToString());
    }

    [Fact]
    public async Task The_ledgers_sweep_reads_only_the_deposits_whose_count_and_state_disagree()
    {
        var plans = (await RecordedAsync()).Periodic;

        // The store's own history, twenty thousand settled payments from before its ledger started, is
        // in the index of what is not counted, and is not read.
        var uncounted = Assert.Single(plans, p => p.Statement.Text.Contains("\"SettlementCounted\" IS NULL") &&
                                                  p.Statement.Text.Contains("\"FirstSeen\" >="));
        Assert.True(uncounted.Uses(ExchangePayDbContext.UncountedIndex), uncounted.ToString());
        var miscounted = Assert.Single(plans, p => p.Statement.Text.Contains("\"SettlementCounted\" IS NOT NULL") &&
                                                   p.Statement.Text.Contains("LIMIT"));
        Assert.True(miscounted.Uses(ExchangePayDbContext.MiscountedIndex), miscounted.ToString());
    }

    [Fact]
    public async Task Crediting_a_deposit_does_not_read_every_reservation_the_account_ever_had()
    {
        var plans = (await RecordedAsync()).Periodic;

        var candidates = Assert.Single(plans, p => p.Touches("Reservations") && p.Statement.Text.Contains("\"ReleasedAt\" IS NULL"));
        Assert.True(candidates.Uses("IX_Reservations_AccountKey_ReleasedAt"), candidates.ToString());
    }

    [Fact]
    public async Task Whether_another_key_of_the_account_credited_a_deposit_is_a_look_into_the_index_of_the_exchanges_ids()
    {
        var plans = (await RecordedAsync()).Periodic;

        // The read returned a deposit nobody owns: before anything is decided about it, the rows of the
        // same deposit under other account keys are asked for (DepositService.OwnedTwins).
        var twins = Assert.Single(plans, p => p.Touches("Deposits") && p.Statement.Text.Contains("\"AccountKey\" <>", StringComparison.Ordinal));
        Assert.True(twins.Uses("IX_Deposits_DepositId"), twins.ToString());
        Assert.False(twins.ReadsAllOf("Deposits"), twins.ToString());
    }

    [Fact]
    public async Task The_indexes_over_a_few_deposits_hold_those_deposits_and_no_others()
    {
        await using var host = await HostWithHistoryAsync(new RecordingDatabase(database));

        // One deposit the exchange has not finished and one whose payment is missing, among twenty
        // thousand others; and of the deposits nobody owns, the few that no person set aside.
        Assert.Equal(1L, await RowsInAsync(ExchangePayDbContext.UnfinishedIndex));
        Assert.Equal(1L, await RowsInAsync(ExchangePayDbContext.PaymentOwedIndex));
        Assert.Equal(1L + History / UndecidedEvery, await RowsInAsync(ExchangePayDbContext.UndecidedIndex));
    }

    // ---- What an invoice asks ------------------------------------------------------------------

    [Fact]
    public async Task An_invoice_never_goes_through_all_reservations_or_all_deposits_from_its_first_address_to_its_end()
    {
        var plans = (await RecordedAsync()).Invoice;

        Assert.True(plans.Count(p => p.Touches("Reservations")) >= 8, "Too few statements about reservations were seen.");
        Assert.Contains(plans, p => p.Touches("Deposits"));
        AssertNoneReadsAll(plans);
    }

    [Fact]
    public async Task When_an_account_was_last_used_is_read_from_the_end_of_an_index_for_each_account()
    {
        var plans = (await RecordedAsync()).Invoice;

        // Two accounts could take the invoice: one question each, and none about both.
        var asked = plans.Where(p => p.Statement.Text.Contains("max(r.\"CreatedAt\")")).ToArray();
        Assert.Equal(2, asked.Length);
        Assert.All(asked, p => Assert.DoesNotContain("GROUP BY", p.Statement.Text));
        // The account with the long history: the newest row of the index, not an aggregate over its rows.
        // (The other account is new, and PostgreSQL knows that any index finds its few rows.)
        Assert.Single(asked, p => p.Uses("IX_Reservations_AccountKey_Asset_CreatedAt") && p.Steps.Any(s => s.Kind == "Limit"));
    }

    // ---- What the pages ask --------------------------------------------------------------------

    [Fact]
    public async Task The_overview_reads_what_waits_and_never_all_reservations_or_all_deposits()
    {
        var plans = (await RecordedAsync()).Overview;

        Assert.True(plans.Count(p => p.Touches("Deposits")) >= 6, "Too few statements about deposits were seen.");
        Assert.True(plans.Count(p => p.Touches("Reservations")) >= 2, "Too few statements about reservations were seen.");
        AssertNoneReadsAll(plans);
        // The three numbers of the page, each from the index that holds only what it counts.
        var counts = plans.Where(p => p.Statement.Text.StartsWith("SELECT count(*)", StringComparison.Ordinal)).ToArray();
        Assert.Contains(counts, p => p.Uses(ExchangePayDbContext.UndecidedIndex));
        Assert.Contains(counts, p => p.Uses(ExchangePayDbContext.PaymentOwedIndex));
        Assert.Contains(counts, p => p.Uses(ExchangePayDbContext.UnfinishedIndex));
        Assert.All(counts, p => Assert.True(
            p.Uses(ExchangePayDbContext.UndecidedIndex) || p.Uses(ExchangePayDbContext.PaymentOwedIndex) || p.Uses(ExchangePayDbContext.UnfinishedIndex),
            p.ToString()));
    }

    [Fact]
    public async Task What_the_overview_says_about_claims_is_counted_among_the_held_ones_and_only_a_few_invoices_come_to_the_page()
    {
        var plans = (await RecordedAsync()).Overview.Where(p => p.Touches("Reservations")).ToArray();

        // The kinds of claims with their numbers, the invoices of each asset, and the few invoices the page names.
        var kinds = Assert.Single(plans, p => p.Statement.Text.Contains("max(r0.\"AmountSlot\")"));
        var invoices = Assert.Single(plans, p => p.Statement.Text.Contains("count(DISTINCT r.\"InvoiceId\")"));
        var named = Assert.Single(plans, p => p.Statement.Text.Contains("ROW_NUMBER()"));
        Assert.Contains("row <= " + OverviewService.MaxHeldListed, named.Statement.Text);
        foreach (var plan in new[] { kinds, invoices, named })
        {
            Assert.False(plan.ReadsAllOf("Reservations"), plan.ToString());
            // Read out of the index that holds the claims that are held now and no other reservation.
            Assert.All(plan.Steps.Where(s => s.Table == "Reservations"), s => Assert.Equal(ExchangePayDbContext.ClaimExclusion, s.Index));
        }
        // No statement brings a row for each claim: each one counts, or is cut to a few rows for an account.
        Assert.All(plans, p => Assert.True(p.Statement.Text.Contains("GROUP BY") || p.Statement.Text.Contains("ROW_NUMBER()"), p.ToString()));
    }

    [Fact]
    public async Task The_settings_page_has_the_database_count_the_invoices_that_wait_among_the_held_claims()
    {
        var plans = (await RecordedAsync()).Settings;

        // One invoice waits, among twenty thousand that once did: the page asks for the number and gets a number.
        var waiting = Assert.Single(plans, p => p.Touches("Reservations"));
        Assert.StartsWith("SELECT count(*)", waiting.Statement.Text);
        Assert.Contains("DISTINCT", waiting.Statement.Text);
        Assert.False(waiting.ReadsAllOf("Reservations"), waiting.ToString());
        Assert.Contains(waiting.Steps, s => s.Table == "Reservations" && s.Index is not null);
        Assert.DoesNotContain(plans, p => p.Touches("Deposits"));
    }

    [Theory]
    [InlineData(DepositLists.Open, ExchangePayDbContext.UndecidedIndex)]
    [InlineData(DepositLists.Unwritten, ExchangePayDbContext.PaymentOwedIndex)]
    [InlineData(DepositLists.Unfinished, ExchangePayDbContext.UnfinishedIndex)]
    public async Task A_list_of_deposits_that_wait_comes_from_the_index_that_holds_only_those(string list, string index)
    {
        var plans = (await RecordedAsync()).Lists[list];

        var rows = Assert.Single(plans, IsListOfDeposits);
        Assert.True(rows.Uses(index), rows.ToString());
    }

    [Fact]
    public async Task A_page_of_the_credited_deposits_is_read_from_the_newest_on_and_not_sorted_out_of_all_of_them()
    {
        var plans = (await RecordedAsync()).Lists[DepositLists.Credited];

        var rows = Assert.Single(plans, IsListOfDeposits);
        Assert.True(rows.Uses("IX_Deposits_FirstSeen"), rows.ToString());
        Assert.False(rows.ReadsAllOf("Deposits"), rows.ToString());
    }

    [Fact]
    public async Task On_the_deposits_page_only_the_counts_of_whole_lists_go_through_all_deposits()
    {
        var lists = (await RecordedAsync()).Lists;

        Assert.Equal(
            new[] { DepositLists.Open, DepositLists.Aside, DepositLists.Credited, DepositLists.Unwritten, DepositLists.Unfinished }.Order(),
            lists.Keys.Order());
        foreach (var (list, plans) in lists)
        {
            Assert.True(plans.Count(p => p.Touches("Deposits")) >= 6, $"Too few statements about deposits were seen for the list {list}.");
            foreach (var plan in plans)
            {
                Assert.False(plan.ReadsAllOf("Reservations"), "Goes through every reservation: " + plan);
                // How many deposits were ever credited, and how many were ever set aside, are counts of
                // the history itself: they cost as much as there is to count. Nothing else may.
                if (plan.ReadsAllOf("Deposits"))
                    Assert.True(IsCountOfAWholeList(plan), "Goes through every deposit: " + plan);
            }
        }
    }

    [Fact]
    public async Task Which_assets_the_stores_invoices_ever_asked_for_costs_one_look_into_an_index_for_each_asset()
    {
        var lists = (await RecordedAsync()).Lists;

        foreach (var plans in lists.Values)
        {
            var asked = plans.Where(p => p.Statement.Text.Contains("ORDER BY r.\"Asset\"")).ToArray();
            // The history is in four assets: one question finds each, and one more finds that there is no fifth.
            Assert.Equal(HistoryAssets.Length + 1, asked.Length);
            Assert.All(asked, p =>
            {
                Assert.True(p.Uses("IX_Reservations_StoreId_Asset_From"), p.ToString());
                // Read in the order of the index: nothing is collected and sorted first.
                Assert.DoesNotContain(p.Steps, s => s.Kind is "Sort" or "Incremental Sort" or "Bitmap Heap Scan");
            });
        }
    }

    [Fact]
    public async Task The_page_of_a_deposit_reads_the_deposit_and_what_is_around_it_only()
    {
        var pages = (await RecordedAsync()).Deposit;

        Assert.Equal(new[] { "d-paid", "d-stray", "d-unfinished" }, pages.Keys.Order());
        foreach (var plans in pages.Values)
        {
            Assert.Contains(plans, p => p.Touches("Deposits"));
            AssertNoneReadsAll(plans);
        }
        // The invoices that are suggested for a deposit nobody owns: the store's, for the asset, around the time.
        var candidates = Assert.Single(pages["d-stray"], p => p.Touches("Reservations") && p.Statement.Text.Contains("\"From\" >="));
        Assert.True(candidates.Uses("IX_Reservations_StoreId_Asset_From"), candidates.ToString());
    }

    // ---- The deposits page, narrowed ------------------------------------------------------------

    /// <summary>What the deposits page is narrowed to in turn. The searches are last.</summary>
    private static readonly string[] Narrowings =
        ["account", "asset", "state", "state not final", "days", "everything", "invoice", "deposit", "nothing"];
    private static bool IsSearch(string by) => by is "invoice" or "deposit" or "nothing";
    private static readonly string[] GrowingLists = [DepositLists.Credited, DepositLists.Aside];

    private static bool IsCount(QueryPlan plan) => plan.Statement.Text.StartsWith("SELECT count(*)", StringComparison.Ordinal);

    /// <summary>A statement that looks for an id: the narrowed list, its count, and the look into the other lists.</summary>
    private static bool IsSearchForAnId(QueryPlan plan) => plan.Touches("Deposits") && plan.Statement.Text.Contains("d.\"DepositId\" =");

    /// <summary>
    /// The statements that count a whole list, as the page sends them when nothing narrows it. A narrowed
    /// count is another statement, however it ends, and is held to the rule of every other statement.
    /// </summary>
    private static HashSet<string> CountsOfWholeLists(Recorded recorded) =>
        recorded.Lists.Values.SelectMany(plans => plans).Where(IsCountOfAWholeList).Select(p => p.Statement.Text).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public async Task Narrowed_the_deposits_page_goes_through_all_deposits_for_the_counts_of_whole_lists_only()
    {
        var recorded = await RecordedAsync();
        var whole = CountsOfWholeLists(recorded);

        Assert.Equal(2, whole.Count);
        Assert.Equal(DepositLists.All.Count * Narrowings.Length, recorded.Narrowed.Count);
        foreach (var ((list, by), plans) in recorded.Narrowed)
        {
            // The page of rows was read. An id that the list does not have is looked for in the other lists too.
            Assert.InRange(plans.Count(IsListOfDeposits), 1, IsSearch(by) ? 2 : 1);
            Assert.Equal(2, plans.Count(p => whole.Contains(p.Statement.Text)));
            foreach (var plan in plans)
            {
                Assert.False(plan.ReadsAllOf("Reservations"), $"{list} by {by} goes through every reservation: " + plan);
                if (plan.ReadsAllOf("Deposits"))
                    Assert.True(whole.Contains(plan.Statement.Text), $"{list} by {by} goes through every deposit: " + plan);
            }
        }
    }

    [Theory]
    [InlineData(DepositLists.Open, ExchangePayDbContext.UndecidedIndex)]
    [InlineData(DepositLists.Unwritten, ExchangePayDbContext.PaymentOwedIndex)]
    [InlineData(DepositLists.Unfinished, ExchangePayDbContext.UnfinishedIndex)]
    public async Task Narrowed_a_list_of_deposits_that_wait_is_read_and_counted_among_those_only(string list, string index)
    {
        var recorded = await RecordedAsync();
        var whole = CountsOfWholeLists(recorded);

        // A deposit that waits for its payment is final at the exchange, so no index is needed to find
        // none that is not final: that one case is left to the rule that no statement reads every deposit.
        foreach (var by in Narrowings.Where(by => !IsSearch(by) && !(list == DepositLists.Unwritten && by == "state not final")))
        {
            var plans = recorded.Narrowed[(list, by)];
            var rows = Assert.Single(plans, IsListOfDeposits);
            Assert.True(rows.Uses(index), $"{list} by {by}: " + rows);
            // Five numbers for the tabs, and the number of deposits that match: counted in the same index.
            var counts = plans.Where(IsCount).ToArray();
            Assert.Equal(6, counts.Length);
            var matching = Assert.Single(counts, c => !whole.Contains(c.Statement.Text) && c.Statement.Parameters.Count > 1);
            Assert.True(matching.Uses(index), $"{list} by {by}: " + matching);
        }
    }

    [Fact]
    public async Task The_two_lists_that_only_grow_are_counted_narrowed_only_for_a_search()
    {
        var recorded = await RecordedAsync();
        var whole = CountsOfWholeLists(recorded);

        foreach (var list in GrowingLists)
        {
            foreach (var by in Narrowings)
            {
                var counts = recorded.Narrowed[(list, by)].Where(IsCount).ToArray();
                // The five numbers of the tabs are always there. A sixth is the number of deposits found.
                Assert.Equal(IsSearch(by) ? 6 : 5, counts.Length);
                Assert.Equal(2, counts.Count(c => whole.Contains(c.Statement.Text)));
                Assert.Equal(IsSearch(by) ? 1 : 0, counts.Count(IsSearchForAnId));
            }
        }
    }

    [Fact]
    public async Task Narrowed_a_page_of_a_list_that_only_grows_is_read_through_an_index_and_never_sorted_out_of_all_deposits()
    {
        var narrowed = (await RecordedAsync()).Narrowed;

        foreach (var list in GrowingLists)
        {
            foreach (var by in Narrowings.Where(by => !IsSearch(by)))
            {
                var rows = Assert.Single(narrowed[(list, by)], IsListOfDeposits);
                Assert.False(rows.ReadsAllOf("Deposits"), $"{list} by {by}: " + rows);
                Assert.Contains(rows.Steps, s => s.Index is { } index && index.StartsWith("IX_Deposits_", StringComparison.Ordinal));
            }
        }
        // With an invoice, the newest come first out of the index of when they were first read, and the
        // read stops when the page is full. This holds for a filter that many deposits pass.
        foreach (var by in new[] { "account", "asset", "state", "days", "everything" })
        {
            var rows = Assert.Single(narrowed[(DepositLists.Credited, by)], IsListOfDeposits);
            Assert.True(rows.Uses("IX_Deposits_FirstSeen"), $"credited by {by}: " + rows);
        }
        // A state the exchange has not finished is in the index that holds only such deposits.
        var unfinished = Assert.Single(narrowed[(DepositLists.Credited, "state not final")], IsListOfDeposits);
        Assert.True(unfinished.Uses(ExchangePayDbContext.UnfinishedIndex), unfinished.ToString());
    }

    [Fact]
    public async Task A_search_for_an_id_is_a_look_into_the_index_of_invoices_and_one_into_the_index_of_the_exchanges_ids()
    {
        var narrowed = (await RecordedAsync()).Narrowed;

        foreach (var list in DepositLists.All)
        {
            foreach (var by in Narrowings.Where(IsSearch))
            {
                var searches = narrowed[(list, by)].Where(IsSearchForAnId).ToArray();
                // The page of rows and their number; where the list has nothing for the id, also the look into the other lists.
                Assert.InRange(searches.Length, 2, 3);
                Assert.Equal(searches.Length - 1, searches.Count(IsListOfDeposits));
                if (by == "nothing")
                    Assert.Equal(3, searches.Length);
                Assert.All(searches, search =>
                {
                    Assert.True(search.Uses("IX_Deposits_InvoiceId"), $"{list} by {by}: " + search);
                    Assert.True(search.Uses("IX_Deposits_DepositId"), $"{list} by {by}: " + search);
                    Assert.False(search.ReadsAllOf("Deposits"), $"{list} by {by}: " + search);
                    Assert.DoesNotContain(search.Steps, s => s.Index == "IX_Deposits_FirstSeen");
                });
            }
        }
        // The invoice and the deposit of the history are among the deposits with an invoice, and are found there at once.
        Assert.Equal(2, narrowed[(DepositLists.Credited, "invoice")].Count(IsSearchForAnId));
        Assert.Equal(2, narrowed[(DepositLists.Credited, "deposit")].Count(IsSearchForAnId));
    }

    private static void AssertNoneReadsAll(IReadOnlyList<QueryPlan> plans)
    {
        foreach (var plan in plans)
        {
            Assert.False(plan.ReadsAllOf("Reservations"), "Goes through every reservation: " + plan);
            Assert.False(plan.ReadsAllOf("Deposits"), "Goes through every deposit: " + plan);
        }
    }

    /// <summary>The statement that reads the rows a deposits page shows.</summary>
    private static bool IsListOfDeposits(QueryPlan plan) =>
        plan.Touches("Deposits") && plan.Statement.Text.Contains("ORDER BY d.\"FirstSeen\" DESC") && plan.Statement.Text.Contains("LIMIT");

    /// <summary>The number of all credited deposits of a store, or of all it set aside.</summary>
    private static bool IsCountOfAWholeList(QueryPlan plan)
    {
        var text = plan.Statement.Text.TrimEnd();
        return text.StartsWith("SELECT count(*)", StringComparison.Ordinal) &&
               (text.EndsWith("AND d.\"InvoiceId\" IS NOT NULL", StringComparison.Ordinal) ||
                text.EndsWith("AND d.\"InvoiceId\" IS NULL AND d.\"SetAsideAt\" IS NOT NULL", StringComparison.Ordinal));
    }

    /// <summary>How many rows an index holds, counted by PostgreSQL itself.</summary>
    private async Task<long> RowsInAsync(string index)
    {
        await database.ExecuteAsync($"VACUUM ANALYZE \"{Schema}\".\"Deposits\"");
        return (long)await database.ScalarAsync<float>(
            $"SELECT reltuples FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{Schema}' AND c.relname = '{index}'");
    }

    private Task<Recorded> RecordedAsync() => database.Recorded ??= RecordAsync();

    /// <summary>
    /// One pass over a server with a long history. First the pages, which change nothing: the overview,
    /// each list of the deposits page and the pages of three deposits. Then everything that runs without
    /// anybody asking: the deposit watcher with a read of the account, the look for payments that were
    /// never written, the releaser, the push hub, the catalogue refresher and the start-up check. Last an
    /// invoice from its first address, over a second look and another network, to its end. Returns how
    /// PostgreSQL runs each statement they sent.
    /// </summary>
    private async Task<Recorded> RecordAsync()
    {
        var recording = new RecordingDatabase(database);
        await using var host = await HostWithHistoryAsync(recording);

        async Task<IReadOnlyList<QueryPlan>> SentByAsync(Func<Task> work)
        {
            recording.Clear();
            await work();
            return await recording.PlansAsync();
        }
        UIExchangePayDepositsController DepositsPage() => Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts,
            host.Reader, host.Invoices, host.Assets, host.Time, host.Names, new PlainLocalizer()), Store);

        var overview = await SentByAsync(async () => Pages.Model<OverviewViewModel>(
            await Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck, host.Assets,
                ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
                host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), Store).Overview()));
        var settings = await SentByAsync(async () => Assert.Equal(1, Pages.Model<StoreSettingsViewModel>(
            await Pages.Arm(new UIExchangePaySettingsController(host.Settings, host.Accounts, host.Reservations, host.Get<SettlementLedger>(),
                host.Assets, new PlainLocalizer()), Store).Settings()).WaitingInvoices));
        var lists = new Dictionary<string, IReadOnlyList<QueryPlan>>(StringComparer.Ordinal);
        foreach (var list in new[] { DepositLists.Open, DepositLists.Aside, DepositLists.Credited, DepositLists.Unwritten, DepositLists.Unfinished })
        {
            lists[list] = await SentByAsync(async () =>
                // Not a page of nothing: every list has a deposit to show.
                Assert.NotEmpty(Pages.Model<DepositsViewModel>(await DepositsPage().Deposits(list)).Deposits));
        }
        // Each list narrowed in turn: by the store's account, on which half of the history is, by an asset
        // and a state that many of its deposits have, by a state that few have, by a week of the history,
        // by all of these together, and by an id: of an invoice, of a deposit, and one that nothing has.
        var narrowed = new Dictionary<(string, string), IReadOnlyList<QueryPlan>>();
        var accountId = (await host.Accounts.ListAsync(Store)).Single().Id;
        var from = host.Now.AddDays(-30).ToString(DepositsViewModel.DayFormat, CultureInfo.InvariantCulture);
        var to = host.Now.AddDays(-24).ToString(DepositsViewModel.DayFormat, CultureInfo.InvariantCulture);
        foreach (var list in DepositLists.All)
        {
            foreach (var by in Narrowings)
            {
                narrowed[(list, by)] = await SentByAsync(async () =>
                {
                    var model = Pages.Model<DepositsViewModel>(await DepositsPage().Deposits(list,
                        account: by is "account" or "everything" ? accountId : null,
                        asset: by is "asset" or "everything" ? "USDT" : null,
                        state: by is "state" or "everything" ? "settled" : by == "state not final" ? "processing" : null,
                        from: by is "days" or "everything" ? from : null,
                        to: by is "days" or "everything" ? to : null,
                        searchText: by switch { "invoice" => "history-inv500", "deposit" => "history-dep500", "nothing" => "no-such-id", _ => null },
                        timezone: "Europe/Berlin"));
                    Assert.True(model.Filtered);
                    Assert.Empty(model.FilterProblems);
                });
            }
        }
        var deposit = new Dictionary<string, IReadOnlyList<QueryPlan>>(StringComparer.Ordinal);
        foreach (var id in new[] { "d-stray", "d-unfinished", "d-paid" })
        {
            var row = await host.DepositAsync(id);
            deposit[id] = await SentByAsync(async () => Pages.Model<DepositViewModel>(await DepositsPage().Deposit(row.Id)));
        }

        // The store switches settlement on: its ledger starts now, after all of its history.
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, new SettlementSettings { Enabled = true }, "user-plans"));

        // Long enough that every read and every look is due again; the invoice is still open.
        host.Advance(DepositFollowPolicy.FollowInterval + TimeSpan.FromSeconds(1));
        var periodic = await SentByAsync(async () =>
        {
            Assert.Equal(1, await host.WatchAsync());
            await host.Releaser.RunAsync();
            // A run that finds more due than it reads at a time asks for the page after the last claim it read.
            await host.Reservations.GetDueAsync(new DuePosition(host.Now.AddDays(-1), "the-claim-before"), ReservationReleaser.PageSize);
            await host.PushHub.SyncAsync();
            await host.Refresher.RunOnceAsync();
            await host.Reconciler.RunAsync();
            await host.Get<SettlementSweep>().Do(CancellationToken.None);
        });

        // The store's first account holds the open invoice's claim; with a second one, two could take the next.
        await host.AddAccountAsync(Store);
        var invoice = await SentByAsync(async () =>
        {
            var reservation = await host.ReserveAsync(Store, "inv-new");
            // The checkout asks again each time it is shown, and the payer may choose another network.
            Assert.Equal(reservation.Id, (await host.ReserveAsync(Store, "inv-new")).Id);
            await host.Reservations.ReserveAsync(host.Request(Store, "inv-new", networkId: "ethereum"));
            Assert.True((await host.Reservations.GetAsync(reservation.Id))!.Active);
            Assert.Single(await host.Reservations.ListForInvoiceAsync("inv-new"));
            host.SetStage("inv-new", InvoiceStage.Settled);
            await host.Reservations.OnInvoicePaidAsync("inv-new");
            await host.Reservations.OnInvoiceEndedAsync("inv-new");
            await host.Reservations.ReleaseAsync(reservation.Id);
        });

        return new Recorded(overview, settings, lists, narrowed, deposit, periodic, invoice);
    }

    /// <summary>
    /// A store in the middle of its work, on top of a long history: an open invoice with a deposit the
    /// exchange has not finished, a deposit nobody asked for that every read returns again, and a deposit
    /// that belongs to an invoice and has no payment on record.
    /// </summary>
    private async Task<TestHost> HostWithHistoryAsync(RecordingDatabase recording)
    {
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store);

        // Arrives before any invoice asks for it, close enough to the first one that every read of the
        // account returns it again.
        account.Exchange.Put(host.Deposit("d-stray", 999m));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]));
        host.Advance(TimeSpan.FromSeconds(150));

        await host.ReserveAsync(Store, "inv-paid");
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("d-paid", 31m));
        Assert.Equal(1, await host.WatchAsync());
        Assert.NotNull((await host.DepositAsync("d-paid")).PaymentId);
        host.SetStage("inv-paid", InvoiceStage.Settled);
        await host.Reservations.OnInvoicePaidAsync("inv-paid");
        host.Advance(TimeSpan.FromMinutes(3));
        await host.Releaser.RunAsync();

        await host.ReserveAsync(Store, "inv-open");
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("d-unfinished", 25m, state: DepositState.Processing));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal("inv-open", (await host.DepositAsync("d-unfinished")).InvoiceId);
        Assert.Null((await host.DepositAsync("d-stray")).InvoiceId);

        // The payment of the first deposit is on the invoice; that it is was never noted on the deposit.
        await database.ExecuteAsync(
            $"UPDATE \"{Schema}\".\"Deposits\" SET \"PaymentId\" = NULL, \"PaymentStatus\" = NULL WHERE \"DepositId\" = 'd-paid'");
        await FillWithHistoryAsync(account, host.Now);
        return host;
    }

    /// <summary>
    /// Two hundred days of a busy past: reservations that were given back and deposits that were paid,
    /// half of them on the account under test, the newest of them recent enough that their late window
    /// is still open.
    /// </summary>
    private async Task FillWithHistoryAsync(TestAccount account, DateTimeOffset now)
    {
        var end = now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "+00";
        var step = (200 * 86400.0 / History).ToString(CultureInfo.InvariantCulture);
        const string key = "CASE WHEN i % 2 = 0 THEN '{0}' ELSE 'binance:history' || (i % 19) END";
        var accountKey = string.Format(CultureInfo.InvariantCulture, key, account.AccountKey);
        var accountId = string.Format(CultureInfo.InvariantCulture, key.Replace("binance:history", "history"), account.Id);
        var asset = $"(ARRAY[{string.Join(",", HistoryAssets.Select(a => $"'{a}'"))}])[i % {HistoryAssets.Length} + 1]";
        const string amount = "(10 + (i % 1000) / 100.0)";
        var moment = $"(TIMESTAMPTZ '{end}' - (({History} - i) * {step} + 3600) * interval '1 second')";
        var store = $"CASE WHEN i % {Stores} = 0 THEN '{Store}' ELSE 'history-store' || (i % {Stores}) END";

        await database.ExecuteAsync(
            $"""
             INSERT INTO "{Schema}"."Reservations" ("Id","StoreId","InvoiceId","PaymentMethodId","AccountId","AccountKey","Asset",
                 "NetworkId","Chain","Address","Mode","Scope","ClaimNetworkId","ClaimAmount","BucketKey","LockKey","Active","AmountSlot",
                 "ExpectedAmount","TolerancePercent","From","ReleaseAt","ReleasedAt","LateUntil","CreatedAt")
             SELECT 'history-r' || i, {store}, 'history-inv' || i, {asset} || '-EXCHANGEPAY', {accountId}, {accountKey}, {asset},
                 'tron', 'TRX', 'T' || md5(i::text), 'ExactAmount', 'Network', 'tron', {amount},
                 {accountKey} || '|' || {asset}, {accountKey} || '|' || {asset} || '|tron|' || {amount}, false, i % 100,
                 {amount}, 0, t, t + interval '20 minutes', t + interval '20 minutes', t + interval '15 minutes' + interval '1 day', t
             FROM (SELECT i, {moment} AS t FROM generate_series(1, {History}) i) history;

             INSERT INTO "{Schema}"."Deposits" ("Id","AccountId","AccountKey","DepositId","Asset","NetworkId","Amount","State","RawStatus",
                 "IsInternal","Timestamp","FirstSeen","LastSeen","Attribution","ReservationId","StoreId","InvoiceId","PaymentMethodId",
                 "PaymentId","PaymentStatus","AssignedManually")
             SELECT 'history-d' || i, {accountId}, {accountKey}, 'history-dep' || i, {asset}, 'tron', {amount}, 'Settled', 'ok',
                 false, t, t + interval '10 seconds', t + interval '5 minutes', 'Matched', 'history-r' || i, {store},
                 'history-inv' || i, {asset} || '-EXCHANGEPAY', {accountKey} || ':history-dep' || i, 'Settled', false
             FROM (SELECT i, {moment} AS t FROM generate_series(1, {History}) i) history;

             INSERT INTO "{Schema}"."Deposits" ("Id","AccountId","AccountKey","DepositId","Asset","NetworkId","Amount","State","RawStatus",
                 "IsInternal","Timestamp","FirstSeen","LastSeen","Attribution","Reason","AssignedManually","SetAsideAt")
             SELECT 'history-s' || i, {accountId}, {accountKey}, 'history-stray' || i, {asset}, 'tron', {amount}, 'Settled', 'ok',
                 false, t, t + interval '10 seconds', t + interval '5 minutes', 'Unmatched', 'history', false,
                 CASE WHEN i % {UndecidedEvery} = 0 THEN NULL ELSE t + interval '1 hour' END
             FROM (SELECT i, {moment} AS t FROM generate_series(1, {History}) i) history WHERE i % {StrayEvery} = 0;

             ANALYZE "{Schema}"."Reservations";
             ANALYZE "{Schema}"."Deposits";
             """);
    }
}
