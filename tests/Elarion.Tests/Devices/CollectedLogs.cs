using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Devices;

/// <summary>What the categories under a prefix logged; everything else in the host is no business of the test.</summary>
internal sealed class CollectedLogs(string categoryPrefix) : ILoggerProvider {
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

    public IReadOnlyList<string> All => [.. _entries.Select(static entry => entry.Message)];

    /// <summary>What a console shows: each message with its exception.</summary>
    public string Printed => string.Join('\n', _entries.Select(static entry => $"{entry.Level}: {entry.Message}\n{entry.Exception}"));

    public IReadOnlyList<string> Of(LogLevel level) {
        return [.. _entries.Where(entry => entry.Level == level).Select(static entry => entry.Message)];
    }

    public ILogger CreateLogger(string categoryName) {
        return new Collector(this, categoryName.StartsWith(categoryPrefix, StringComparison.Ordinal));
    }

    public void Dispose() {
    }

    private sealed class Collector(CollectedLogs logs, bool collects) : ILogger {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return collects;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            if (collects) logs._entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }
}
