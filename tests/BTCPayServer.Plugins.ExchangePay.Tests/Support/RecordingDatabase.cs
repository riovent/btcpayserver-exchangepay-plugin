using System.Data.Common;
using System.Text.Json;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>One statement the plugin sent to the database, with the values it sent along.</summary>
public sealed record SentStatement(string Text, IReadOnlyList<NpgsqlParameter> Parameters);

/// <summary>One step of the way PostgreSQL runs a statement.</summary>
/// <param name="Kind">PostgreSQL's name of the step: "Seq Scan", "Index Scan", "Bitmap Index Scan"...</param>
public sealed record PlanStep(string Kind, string? Table, string? Index);

/// <summary>How PostgreSQL would run a statement with the values that were sent with it.</summary>
public sealed record QueryPlan(SentStatement Statement, IReadOnlyList<PlanStep> Steps, string Json)
{
    /// <summary>True when the plan goes through every row of the table.</summary>
    public bool ReadsAllOf(string table) => Steps.Any(s => s.Kind == "Seq Scan" && s.Table == table);

    public bool Uses(string index) => Steps.Any(s => s.Index == index);

    public bool Touches(string table) => Steps.Any(s => s.Table == table);

    public override string ToString() => Statement.Text + Environment.NewLine + Json;
}

/// <summary>
/// The test database, with a note of every statement the plugin sends to it: a test can then ask
/// PostgreSQL how it runs exactly what the plugin asked, not a copy of it written for the test.
/// </summary>
public sealed class RecordingDatabase : IDbContextFactory<ExchangePayDbContext>
{
    private readonly string _connectionString;
    private readonly DbContextOptions<ExchangePayDbContext> _options;
    private readonly Recorder _recorder = new();

    public RecordingDatabase(TestDatabase database)
    {
        _connectionString = database.ConnectionString;
        var options = new DbContextOptionsBuilder<ExchangePayDbContext>();
        options.UseBTCPayServerDatabase(_connectionString, ExchangePayConstants.MigrationsHistoryTable);
        options.AddInterceptors(_recorder);
        _options = options.Options;
    }

    public ExchangePayDbContext CreateDbContext() => new(_options);

    /// <summary>What was sent since the last <see cref="Clear"/>, in order.</summary>
    public IReadOnlyList<SentStatement> Sent => _recorder.Sent();

    public void Clear() => _recorder.Clear();

    /// <summary>
    /// The plans of everything that was sent and that PostgreSQL can explain by itself: one statement that
    /// reads, changes or deletes rows. Nothing is run again.
    /// </summary>
    public async Task<IReadOnlyList<QueryPlan>> PlansAsync()
    {
        var plans = new List<QueryPlan>();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        foreach (var statement in Sent)
        {
            if (!CanBeExplained(statement.Text))
                continue;
            await using var command = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + statement.Text, connection);
            foreach (var parameter in statement.Parameters)
                command.Parameters.Add(parameter.Clone());
            var json = (string)(await command.ExecuteScalarAsync())!;
            using var document = JsonDocument.Parse(json);
            var steps = new List<PlanStep>();
            Collect(document.RootElement[0].GetProperty("Plan"), steps);
            plans.Add(new QueryPlan(statement, steps, json));
        }
        return plans;
    }

    private static bool CanBeExplained(string text)
    {
        var trimmed = text.Trim().TrimEnd(';');
        // Rows that are saved go out several statements at a time; they are looked up by their key.
        if (trimmed.Contains(';'))
            return false;
        return trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    private static void Collect(JsonElement node, List<PlanStep> steps)
    {
        steps.Add(new PlanStep(
            node.GetProperty("Node Type").GetString()!,
            node.TryGetProperty("Relation Name", out var table) ? table.GetString() : null,
            node.TryGetProperty("Index Name", out var index) ? index.GetString() : null));
        if (!node.TryGetProperty("Plans", out var children))
            return;
        foreach (var child in children.EnumerateArray())
            Collect(child, steps);
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        private readonly List<SentStatement> _sent = [];

        public IReadOnlyList<SentStatement> Sent()
        {
            lock (_sent)
                return _sent.ToArray();
        }

        public void Clear()
        {
            lock (_sent)
                _sent.Clear();
        }

        private void Note(DbCommand command)
        {
            // A copy: the command and its values are reused or disposed once it has run.
            var parameters = command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray();
            lock (_sent)
                _sent.Add(new SentStatement(command.CommandText, parameters));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }
    }
}
