using System.Data.Common;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// The plugin's database through contexts a test can stop right before or right after they write: the
/// moments another server process, which sees none of this one's locks, or a request that is given up,
/// can fall into. Without a step set it is the database it wraps.
/// </summary>
internal sealed class SteppedDatabase : IDbContextFactory<ExchangePayDbContext>
{
    private readonly IDbContextFactory<ExchangePayDbContext> _inner;
    private Func<Task>? _beforeSave;
    private Func<string, bool>? _statement;
    private Func<Task>? _beforeStatement;
    private Func<string, bool>? _written;
    private Func<Task>? _afterStatement;
    private Func<string, bool>? _query;
    private Func<Task>? _beforeQuery;

    public SteppedDatabase(TestDatabase database) =>
        _inner = database.FactoryWith(new Saves(this), new Statements(this));

    /// <summary>Runs once, before the next save of the rows a context has loaded and changed.</summary>
    public void BeforeNextSave(Func<Task> step) => Volatile.Write(ref _beforeSave, step);

    /// <summary>Runs once, before the next statement that changes rows directly and whose text is accepted.</summary>
    public void BeforeNextStatement(Func<string, bool> accepts, Func<Task> step)
    {
        Volatile.Write(ref _statement, accepts);
        Volatile.Write(ref _beforeStatement, step);
    }

    /// <summary>Runs once, after the next statement that changes rows directly and whose text is accepted went through.</summary>
    public void AfterNextStatement(Func<string, bool> accepts, Func<Task> step)
    {
        Volatile.Write(ref _written, accepts);
        Volatile.Write(ref _afterStatement, step);
    }

    /// <summary>Runs once, before the next query whose text is accepted. A step that throws is a query that failed.</summary>
    public void BeforeNextQuery(Func<string, bool> accepts, Func<Task> step)
    {
        Volatile.Write(ref _query, accepts);
        Volatile.Write(ref _beforeQuery, step);
    }

    public ExchangePayDbContext CreateDbContext() => _inner.CreateDbContext();

    private sealed class Saves(SteppedDatabase owner) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref owner._beforeSave, null) is { } step)
                await step();
            return result;
        }
    }

    private sealed class Statements(SteppedDatabase owner) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref owner._statement) is { } accepts && accepts(command.CommandText) &&
                Interlocked.Exchange(ref owner._beforeStatement, null) is { } step)
            {
                Volatile.Write(ref owner._statement, null);
                await step();
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref owner._query) is { } accepts && accepts(command.CommandText) &&
                Interlocked.Exchange(ref owner._beforeQuery, null) is { } step)
            {
                Volatile.Write(ref owner._query, null);
                await step();
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref owner._written) is { } accepts && accepts(command.CommandText) &&
                Interlocked.Exchange(ref owner._afterStatement, null) is { } step)
            {
                Volatile.Write(ref owner._written, null);
                await step();
            }
            return result;
        }
    }
}
