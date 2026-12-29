using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// What a host on PostgreSQL waits for: its round trips and its commits, each with its text. A batch is one round trip, which
/// <see cref="Elarion.Sql.ISqlCommandListener"/>, who is told of statements, cannot say.
/// </summary>
/// <remarks>
/// Read from Npgsql's own log, so nothing of the tier under test does the counting. <c>BEGIN</c> is in no count: Npgsql sends it
/// with the statement after it. <c>COMMIT</c> is a round trip of its own and counts as a commit only. A host's workers run beside
/// a test, so a test that counts picks what it counts by its text.
/// </remarks>
internal sealed class RoundTrips : ILoggerProvider, ILogger {
    private readonly Lock _gate = new();
    private readonly List<string> _sent = [];
    private readonly List<string> _committed = [];

    // The statements of the transactions that are open, by the number Npgsql gives a physical connection.
    private readonly Dictionary<object, List<string>> _open = [];
    private int _transactions;

    /// <summary>The round trips that carried statements, in their order.</summary>
    public IReadOnlyList<string> Sent {
        get {
            lock (_gate) return [.. _sent];
        }
    }

    /// <summary>The transactions that committed, in their order, each with what it sent.</summary>
    public IReadOnlyList<string> Committed {
        get {
            lock (_gate) return [.. _committed];
        }
    }

    /// <summary>The transactions that began, however they ended.</summary>
    public int Transactions {
        get {
            lock (_gate) return _transactions;
        }
    }

    /// <summary>Makes the host whose <paramref name="services"/> these are count here.</summary>
    public void AddTo(IServiceCollection services) {
        services.AddLogging(logging => logging.AddProvider(this).AddFilter<RoundTrips>("Npgsql", LogLevel.Debug));
    }

    /// <summary>Forgets what was counted so far.</summary>
    public void Clear() {
        lock (_gate) {
            _sent.Clear();
            _committed.Clear();
            _transactions = 0;
        }
    }

    public ILogger CreateLogger(string categoryName) => this;

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
        if (eventId.Name is not { } name || state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;

        var executed = name.StartsWith("CommandExecutionCompleted", StringComparison.Ordinal)
                       || name.StartsWith("BatchExecutionCompleted", StringComparison.Ordinal);
        if (!executed && name is not ("StartedTransaction" or "CommittedTransaction" or "RolledBackTransaction")) return;

        var connection = values.First(static value => value.Key == "ConnectorId").Value!;
        lock (_gate) {
            if (executed) {
                var text = formatter(state, exception);
                _sent.Add(text);
                if (_open.TryGetValue(connection, out var transaction)) transaction.Add(text);
            }
            else if (name == "StartedTransaction") {
                _open[connection] = [];
                _transactions++;
            }
            else if (_open.Remove(connection, out var ended) && name == "CommittedTransaction") {
                _committed.Add(string.Join('\n', ended));
            }
        }
    }

    public void Dispose() { }
}
