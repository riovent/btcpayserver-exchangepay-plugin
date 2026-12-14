using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>One log entry with everything a log sink could write out.</summary>
/// <param name="Arguments">The values of the message's placeholders: a structured sink stores them on their own.</param>
public sealed record LogLine(string Category, LogLevel Level, string Message, string? Exception, IReadOnlyList<string> Arguments)
{
    public string Everything => string.Join('\n', new[] { Message, Exception }.Concat(Arguments).Where(t => !string.IsNullOrEmpty(t)));
}

/// <summary>Keeps every log entry the services write, so a test can look for what must never be in a log.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<LogLine> _lines = new();

    public IReadOnlyList<LogLine> Lines => _lines.ToArray();

    /// <summary>What the test wants to happen right after a line was written.</summary>
    public Action<LogLine>? Written { get; set; }

    /// <summary>All entries as one text: messages, placeholder values and exception texts.</summary>
    public string Everything => string.Join('\n', _lines.Select(l => l.Everything));

    public IReadOnlyList<LogLine> Of<T>() => _lines.Where(l => l.Category == typeof(T).FullName).ToArray();

    public IReadOnlyList<LogLine> At(LogLevel level) => _lines.Where(l => l.Level == level).ToArray();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public ILogger<T> For<T>() => new Logger<T>(new Factory(this));

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var arguments = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.Where(p => p.Key != "{OriginalFormat}").Select(p => p.Value?.ToString() ?? "").ToArray()
                : [];
            var line = new LogLine(category, logLevel, formatter(state, exception), exception?.ToString(), arguments);
            owner._lines.Enqueue(line);
            owner.Written?.Invoke(line);
        }
    }

    private sealed class Factory(CapturedLogs owner) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => owner.CreateLogger(categoryName);

        public void Dispose()
        {
        }
    }
}
