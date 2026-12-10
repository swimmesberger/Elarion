using System.Collections.Concurrent;

namespace Elarion.Testing.Sql;

/// <summary>
/// Where test databases come from, and the pool that gives every parallel test worker one of its own (ADR-0154). A
/// fixture leases a database for its lifetime and returns it when it is disposed; the next fixture of the same pool
/// gets it back already migrated, so a test run migrates as many databases as fixtures ran at the same time, not one
/// per fixture. <see cref="SqliteTestServer"/> makes files; <c>PostgreSqlTestServer</c> (Elarion.Testing.PostgreSql)
/// makes databases on a server in a container.
/// </summary>
/// <remarks>
/// A pool is named: the databases of one pool were migrated by one application's plan, and a fixture of another
/// application asks for another pool. A subclass creates and drops the databases; the pool is this class's.
/// </remarks>
public abstract class TestDatabaseServer : IAsyncDisposable {
    private readonly ConcurrentDictionary<string, ConcurrentBag<ElarionTestDatabase>> _idle = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ElarionTestDatabase, byte> _created = new();
    private int _disposed;

    /// <summary>
    /// Leases a database of <paramref name="pool"/>: an idle one that an earlier lease returned
    /// (<see cref="TestDatabaseLease.Reused"/>), or a new, empty one.
    /// </summary>
    /// <param name="pool">The pool's name; one per application whose plan migrates the databases.</param>
    /// <param name="cancellationToken">Cancels creating a database.</param>
    /// <exception cref="TestDatabaseUnavailableException">The server cannot be reached or started (no container runtime).</exception>
    public async Task<TestDatabaseLease> LeaseAsync(string pool, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(pool);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_idle.TryGetValue(pool, out var idle) && idle.TryTake(out var database))
            return new TestDatabaseLease(this, pool, database, true);

        database = await CreateDatabaseAsync(cancellationToken);
        _created[database] = 0;
        return new TestDatabaseLease(this, pool, database, false);
    }

    /// <summary>Creates an empty database; a server that cannot start throws <see cref="TestDatabaseUnavailableException"/>.</summary>
    /// <param name="cancellationToken">Cancels the creation.</param>
    protected abstract Task<ElarionTestDatabase> CreateDatabaseAsync(CancellationToken cancellationToken);

    /// <summary>Drops a database this server created; called for a discarded lease and when the server is disposed.</summary>
    /// <param name="database">The database.</param>
    protected abstract ValueTask DropDatabaseAsync(ElarionTestDatabase database);

    /// <summary>Drops every database the server created; a subclass then stops what it started.</summary>
    public virtual async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var database in _created.Keys) await DropQuietlyAsync(database);
        _created.Clear();
        _idle.Clear();
        GC.SuppressFinalize(this);
    }

    internal async ValueTask ReturnAsync(string pool, ElarionTestDatabase database, bool discard) {
        if (discard || Volatile.Read(ref _disposed) != 0) {
            if (_created.TryRemove(database, out _)) await DropQuietlyAsync(database);
            return;
        }

        _idle.GetOrAdd(pool, _ => []).Add(database);
    }

    private async ValueTask DropQuietlyAsync(ElarionTestDatabase database) {
        try {
            await DropDatabaseAsync(database);
        }
        catch (Exception) {
            // Teardown after the tests ran: a database left behind on a throwaway server must not fail the run.
        }
    }
}

/// <summary>
/// A database leased from a <see cref="TestDatabaseServer"/> for one fixture. Disposing it returns the database to its
/// pool, or drops it when <see cref="Discard"/> was called.
/// </summary>
public sealed class TestDatabaseLease : IAsyncDisposable {
    private readonly TestDatabaseServer _server;
    private readonly string _pool;
    private bool _discard;
    private int _disposed;

    internal TestDatabaseLease(TestDatabaseServer server, string pool, ElarionTestDatabase database, bool reused) {
        _server = server;
        _pool = pool;
        Database = database;
        Reused = reused;
    }

    /// <summary>The leased database.</summary>
    public ElarionTestDatabase Database { get; }

    /// <summary>
    /// Whether an earlier lease used the database: it is migrated, and holds what the last test there left, so the
    /// fixture resets it before the first test.
    /// </summary>
    public bool Reused { get; }

    /// <summary>Drops the database instead of returning it: a host that failed to start may have left it half-migrated.</summary>
    public void Discard() {
        _discard = true;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _server.ReturnAsync(_pool, Database, _discard);
    }
}

/// <summary>
/// The test database server cannot be reached or started, typically because no container runtime runs. A fixture
/// reports it as <see cref="ElarionTestFixture.UnavailableReason"/>, so that a test can skip instead of failing.
/// </summary>
public sealed class TestDatabaseUnavailableException : Exception {
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Why the server is unavailable.</param>
    /// <param name="innerException">The failure behind it.</param>
    public TestDatabaseUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException) {
    }
}
