using System.Data.Common;
using Elarion.Sql;

namespace Elarion.Testing.Sql;

/// <summary>
/// Counts the statements the SQL tier sends to one test database, per session (ADR-0154). The same statement text run
/// many times on one session's connection is a query per row — a loop that loads each row's children one by one — and
/// <see cref="Repeated"/> reports it. The tier's statements carry their values as parameters, so equal text is the
/// same statement and no parser is needed. Statements an EF Core context sends are not seen.
/// </summary>
/// <remarks>
/// The fixture starts it and clears it before every test (<see cref="ElarionTestFixture.ResetAsync"/>,
/// <see cref="ElarionTestFixture.BeginScopeAsync"/>); a test reads it after the code under test ran. Only connections
/// to the fixture's database are counted, so fixtures running in parallel do not see each other's statements.
/// </remarks>
/// <example>
/// <code>
/// await using (var scope = await fixture.BeginScopeAsync()) await scope.SendAsync(new ListOrders.Query(), ct);
/// fixture.Statements.Repeated().Should().BeEmpty();
/// </code>
/// </example>
public sealed class SqlStatementLog : IDisposable {
    private readonly ElarionTestDatabase _database;
    private readonly Lock _gate = new();
    private readonly Dictionary<DbConnection, Dictionary<string, int>> _sessions = new(ReferenceEqualityComparer.Instance);
    private readonly IDisposable _subscription;

    private SqlStatementLog(ElarionTestDatabase database) {
        _database = database;
        _subscription = SqlCommandListeners.Add(new Listener(this));
    }

    /// <summary>The statements counted since the log was started or last cleared.</summary>
    public int Count {
        get {
            lock (_gate) return _sessions.Values.Sum(statements => statements.Values.Sum());
        }
    }

    /// <summary>Starts counting the statements sent to <paramref name="database"/>; dispose the log to stop.</summary>
    /// <param name="database">The database whose statements are counted.</param>
    public static SqlStatementLog Start(ElarionTestDatabase database) {
        ArgumentNullException.ThrowIfNull(database);
        return new SqlStatementLog(database);
    }

    /// <summary>
    /// The statements one session ran at least <paramref name="atLeast"/> times since the log was cleared, the most
    /// repeated first.
    /// </summary>
    /// <param name="atLeast">How many runs on one session make a statement repeated; at least 2.</param>
    public IReadOnlyList<SqlRepeatedStatement> Repeated(int atLeast = 5) {
        ArgumentOutOfRangeException.ThrowIfLessThan(atLeast, 2);
        lock (_gate) {
            return [
                .. _sessions.Values
                    .SelectMany(statements => statements)
                    .Where(statement => statement.Value >= atLeast)
                    .Select(statement => new SqlRepeatedStatement { CommandText = statement.Key, Count = statement.Value })
                    .OrderByDescending(statement => statement.Count)
                    .ThenBy(statement => statement.CommandText, StringComparer.Ordinal)
            ];
        }
    }

    /// <summary>Forgets every statement counted so far.</summary>
    public void Clear() {
        lock (_gate) _sessions.Clear();
    }

    /// <summary>Stops counting.</summary>
    public void Dispose() {
        _subscription.Dispose();
        Clear();
    }

    private void Record(DbCommand command) {
        if (command.Connection is not { } connection) return;

        lock (_gate) {
            if (!_sessions.TryGetValue(connection, out var statements)) {
                if (!_database.IsConnectionTo(connection)) return;

                _sessions[connection] = statements = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            statements[command.CommandText] = statements.GetValueOrDefault(command.CommandText) + 1;
        }
    }

    private sealed class Listener(SqlStatementLog log) : ISqlCommandListener {
        public void OnCommand(DbCommand command) {
            log.Record(command);
        }
    }
}

/// <summary>A statement one session ran many times, as <see cref="SqlStatementLog.Repeated"/> reports it.</summary>
public sealed record SqlRepeatedStatement {
    /// <summary>The statement's text, with its parameters as placeholders.</summary>
    public required string CommandText { get; init; }

    /// <summary>How often one session ran it.</summary>
    public required int Count { get; init; }
}
