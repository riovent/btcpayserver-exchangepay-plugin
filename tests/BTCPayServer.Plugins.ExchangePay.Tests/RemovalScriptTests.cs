using System.Text.RegularExpressions;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The script that removes the plugin's data from a server where the plugin itself is already gone. It
/// has to leave what the plugin's own page leaves: the same rows in BTCPay Server's tables, and the
/// database of a server that never had the plugin.
/// </summary>
public sealed partial class RemovalScriptTests
{
    private static readonly string Script = RepositoryFiles.Read("docs", "remove-exchangepay.sql");

    /// <summary>The tables of BTCPay Server the plugin's traces are in, and the ones its history hangs on.</summary>
    private static readonly string[] Tables = ["Stores", "Settings", "Payouts", "Invoices", "Payments", "PullPayments"];

    private sealed record Row(string Table, string Id, string Content, string Place);

    /// <summary>Every row of the tables as text, and where it stands: a row that is written again moves.</summary>
    private static async Task<List<Row>> RowsAsync(NpgsqlConnection connection)
    {
        var rows = new List<Row>();
        foreach (var table in Tables)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT \"Id\"::text, to_jsonb(r)::text, ctid::text FROM \"{table}\" AS r ORDER BY \"Id\"", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(new Row(table, reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    private static async Task<List<Row>> RowsAsync(TestDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        return await RowsAsync(connection);
    }

    private static string[] ContentOf(IEnumerable<Row> rows) => rows.Select(row => $"{row.Table} {row.Id}: {row.Content}").ToArray();

    private static string[] Written(IReadOnlyList<Row> before, IReadOnlyList<Row> after) =>
        before.Zip(after).Where(pair => pair.First.Place != pair.Second.Place).Select(pair => $"{pair.First.Table} {pair.First.Id}").ToArray();

    private static string[] Changed(IReadOnlyList<Row> before, IReadOnlyList<Row> after) =>
        before.Zip(after).Where(pair => pair.First.Content != pair.Second.Content).Select(pair => $"{pair.First.Table} {pair.First.Id}").ToArray();

    [GeneratedRegex(@"^\s*(BEGIN|COMMIT);\s*$", RegexOptions.Multiline)]
    private static partial Regex TransactionLine();

    [GeneratedRegex(@"'(cex[a-z0-9]*)'")]
    private static partial Regex RateSource();

    [Fact]
    public void The_script_is_one_transaction_any_client_can_run_and_names_what_the_plugin_names()
    {
        var statements = Script.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith("--", StringComparison.Ordinal)).ToList();

        // All of it or none of it, with no command only one client knows.
        Assert.Equal("BEGIN;", statements[0]);
        Assert.Equal("COMMIT;", statements[^1]);
        Assert.Equal(["BEGIN", "COMMIT"], TransactionLine().Matches(Script).Select(match => match.Groups[1].Value));
        Assert.DoesNotContain(statements, line => line.StartsWith('\\'));
        // The plugin's own names, as the plugin writes them.
        Assert.Contains($"DROP SCHEMA IF EXISTS \"{ExchangePayConstants.DatabaseSchema}\" CASCADE;", statements);
        Assert.Contains($"DROP TABLE IF EXISTS \"{ExchangePayConstants.MigrationsHistoryTable}\";", statements);
        Assert.Contains($"ILIKE '%-{ExchangePayConstants.PaymentMethodSuffix}'", Script);
        // An exchange that is added gets a rate source, and the script has to know it.
        Assert.Equal(RemovalEdits.RateSourceIds.Order(StringComparer.Ordinal), RateSource().Matches(Script).Select(match => match.Groups[1].Value));
    }

    [Fact]
    public async Task The_script_and_the_plugin_s_page_leave_the_same_rows_in_BTCPay_Server_s_tables()
    {
        await using var server = await RemovalServer.StartAsync();
        var seeded = await server.SeedAsync();
        // BTCPay Server takes the names of payment methods without regard to case, so a row that spells
        // one in small letters is the plugin's as well: here a payment, and the prompt of another invoice.
        // And an invoice may name one of its methods as the one to open first: here the plugin's, on an
        // invoice that will lose it.
        var usdt = Checkout.Id().ToString();
        var small = usdt.ToLowerInvariant();
        await server.Database.ExecuteAsync(
            $"UPDATE \"Payments\" SET \"PaymentMethodId\" = '{small}' WHERE \"InvoiceDataId\" = '{seeded.Paid}'");
        await server.Database.ExecuteAsync(
            $"UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\" #- '{{prompts,{usdt}}}', '{{prompts,{small}}}', \"Blob2\" #> '{{prompts,{usdt}}}') "
            + $"WHERE \"Id\" = '{seeded.PaidBeside}'");
        await server.Database.ExecuteAsync(
            $"UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\", '{{defaultPaymentMethod}}', '\"{usdt}\"') WHERE \"Id\" = '{seeded.Open}'");
        // And a store that took gift cards wrote into the prompt of which exchanges: here on the paid invoice.
        await server.Database.ExecuteAsync(
            $"UPDATE \"Invoices\" SET \"Blob2\" = jsonb_set(\"Blob2\", '{{prompts,{usdt},details,giftCards}}', '[\"whitebit\"]') WHERE \"Id\" = '{seeded.Paid}'");
        Assert.Equal(1L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Invoices\" WHERE \"Id\" = '{seeded.Paid}' AND \"Blob2\" #> '{{prompts,{usdt},details}}' ? 'giftCards'"));
        Assert.Equal(1L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Payments\" WHERE \"InvoiceDataId\" = '{seeded.Paid}' AND \"PaymentMethodId\" = '{small}'"));
        Assert.Equal(1L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Invoices\" WHERE \"Id\" = '{seeded.PaidBeside}' AND \"Blob2\" -> 'prompts' ? '{small}' AND NOT \"Blob2\" -> 'prompts' ? '{usdt}'"));
        Assert.Equal(1L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Invoices\" WHERE \"Id\" = '{seeded.Open}' AND \"Blob2\" ->> 'defaultPaymentMethod' = '{usdt}' AND \"Blob2\" -> 'prompts' ? '{usdt}'"));
        var before = await RowsAsync(server.Database);

        // The script first, in a transaction that is taken back: both ways then start from the same rows.
        List<Row> byScript;
        await using (var connection = new NpgsqlConnection(server.Database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var script = new NpgsqlCommand(TransactionLine().Replace(Script, ""), connection, transaction))
                await script.ExecuteNonQueryAsync();
            byScript = await RowsAsync(connection);
            await transaction.RollbackAsync();
        }
        Assert.Equal(ContentOf(before), ContentOf(await RowsAsync(server.Database)));

        var removal = server.Removal();
        Assert.True(removal.Start());
        await removal.Run;
        Assert.True(removal.Progress.Stage == RemovalStage.Done, removal.Progress.Error);
        var byPage = await RowsAsync(server.Database);

        Assert.Equal(ContentOf(byPage), ContentOf(byScript));
        Assert.DoesNotContain(ContentOf(byScript), row => row.Contains("giftCards", StringComparison.Ordinal));
        // The script writes the rows it changes and no other: every other row stands where it stood.
        string[] expected =
        [
            "Stores store-only", "Stores store-with", "Settings BTCPayServer.Services.PoliciesSettings",
            "Payouts ours-to-approve", "Payouts ours-to-pay",
            $"Invoices {seeded.Paid}", $"Invoices {seeded.PaidBeside}", $"Invoices {seeded.Open}", $"Invoices {seeded.Unopened}"
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), Changed(before, byScript).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), Written(before, byScript).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), Changed(before, byPage).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Run_as_it_stands_the_script_leaves_the_database_of_a_server_that_never_had_the_plugin()
    {
        await using var server = await RemovalServer.StartAsync();
        await using var never = await DatabaseWithoutThePlugin.CreateAsync(withBTCPayServer: true);
        var seeded = await server.SeedAsync();
        var untouched = await DatabaseCatalog.ReadAsync(never.ConnectionString);

        await server.Database.ExecuteAsync(Script);

        Assert.Equal(untouched, await DatabaseCatalog.ReadAsync(server.Database.ConnectionString));
        Assert.Equal(PayoutState.Cancelled, await server.PayoutStateAsync("ours-to-pay"));
        Assert.Equal(PayoutState.InProgress, await server.PayoutStateAsync("ours-in-progress"));
        Assert.Equal(PayoutState.AwaitingPayment, await server.PayoutStateAsync("theirs-to-pay"));
        // What still names the plugin is what the history of the paid invoices needs.
        const string named = "::text ILIKE '%exchangepay%'";
        Assert.Equal(0L, await server.Database.ScalarAsync<long>(
            $"SELECT count(*) FROM \"Stores\" WHERE \"DerivationStrategies\"{named} OR \"StoreBlob\"{named} OR \"DefaultCrypto\"{named}"));
        Assert.Equal(0L, await server.Database.ScalarAsync<long>($"SELECT count(*) FROM \"Settings\" WHERE \"Value\"{named}"));
        Assert.Equal(new[] { seeded.Paid, seeded.PaidBeside }.Order(StringComparer.Ordinal),
            (await server.Database.ScalarAsync<string>($"SELECT string_agg(\"Id\", ',' ORDER BY \"Id\") FROM \"Invoices\" WHERE \"Blob2\"{named}"))
            .Split(',').Order(StringComparer.Ordinal));
        // BTCPay Server reads the paid invoices as before.
        Assert.Equal(InvoiceStatus.Settled, (await server.Checkout.InvoiceAsync(seeded.Paid)).Status);
        Assert.Equal(40m, (await server.Checkout.InvoiceAsync(seeded.Paid)).PaidAmount.Net);

        // A second run finds nothing to do, and a database that never had the plugin is left as it is.
        var once = await RowsAsync(server.Database);
        await server.Database.ExecuteAsync(Script);
        await never.ExecuteAsync(Script);

        var twice = await RowsAsync(server.Database);
        Assert.Equal(ContentOf(once), ContentOf(twice));
        Assert.Empty(Written(once, twice));
        Assert.Equal(untouched, await DatabaseCatalog.ReadAsync(never.ConnectionString));
    }

    [Fact]
    public void The_guide_to_removing_names_the_page_the_phrase_and_the_script_as_the_plugin_has_them()
    {
        var guide = RepositoryFiles.Read("docs", "removing.md");

        Assert.Contains($"`/{ExchangePayConstants.RemovalRoute}`", guide);
        Assert.Contains($"`{PluginRemoval.ConfirmationPhrase}`", guide);
        Assert.Contains($"`{ExchangePayConstants.DatabaseSchema}`", guide);
        Assert.Contains($"`{ExchangePayConstants.MigrationsHistoryTable}`", guide);
        // The guide sends to the script the tests above run, and runs it the way the script's own top says.
        Assert.Contains("(remove-exchangepay.sql)", guide);
        const string command = "psql --set ON_ERROR_STOP=1 --file remove-exchangepay.sql";
        Assert.Contains(command, guide);
        Assert.Contains(command, Script);
        Assert.Contains("docs/removing.md", Script);
        // And the README sends to the guide.
        Assert.Contains("(docs/removing.md)", RepositoryFiles.Read("README.md"));
    }
}
