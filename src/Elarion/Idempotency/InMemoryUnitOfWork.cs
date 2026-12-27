using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Idempotency;

/// <summary>
/// A no-op <see cref="IUnitOfWork"/> for single-instance dev/test hosts with no database transaction. Commit
/// and rollback do nothing; the in-memory store manages its own dedup state and honors abandon/complete
/// explicitly. Registering a database for the SQL session (<c>AddElarionPostgreSql</c>, <c>AddElarionSqlite</c>)
/// replaces it with the session, whose transaction is the unit of work on both host tiers (ADR-0142).
/// </summary>
/// <remarks>
/// It keeps the advisory locks of an exclusive command (ADR-0156) per key, in a table shared by the scopes of the
/// process, from the moment they are taken until its outermost scope ends, so a handler test without a database still
/// excludes. A wait past the lock timeout fails as a lock that was not available.
/// </remarks>
internal sealed class InMemoryUnitOfWork(
    ILogger<InMemoryUnitOfWork>? logger = null,
    InMemoryAdvisoryLocks? locks = null,
    InMemoryUnitOfWorkWarning? warning = null) : IUnitOfWork {
    private readonly InMemoryAdvisoryLocks _locks = locks ?? InMemoryAdvisoryLocks.Shared;

    // The unit of work is scoped, one per request; the warning is the host's, so it is logged once per host.
    private readonly InMemoryUnitOfWorkWarning _warning = warning ?? new InMemoryUnitOfWorkWarning();

    // The outermost scope of this unit of work while it is open; scopes begun inside it stand alone but leave the locks
    // to it, as a nested scope leaves them to the transaction it joined.
    private OutermostScope? _outermost;

    /// <inheritdoc />
    public bool IsOpen => _outermost is not null;

    /// <inheritdoc />
    public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
        WarnOnce();
        if (_outermost is not null)
            return new ValueTask<IUnitOfWorkScope>(NoopScope.Instance);

        _outermost = new OutermostScope(this, options.LockTimeout);
        return new ValueTask<IUnitOfWorkScope>(_outermost);
    }

    /// <inheritdoc />
    public async ValueTask AdvisoryLockAsync(IReadOnlyList<string> keys, TimeSpan? lockTimeout, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(keys);
        var scope = _outermost ?? throw new InvalidOperationException(
            "An advisory lock needs an open unit of work: outside one it would protect nothing.");

        await scope.LockAsync(keys, lockTimeout ?? scope.LockTimeout, ct).ConfigureAwait(false);
    }

    private void WarnOnce() {
        if (logger is null || !_warning.TryClaim()) return;

        logger.LogWarning(
            "The in-memory (no-op) IUnitOfWork is in use: commit and rollback do nothing, so a failed command's " +
            "writes are NOT rolled back. It is for single-process dev/test only. Register the database " +
            "(AddElarionPostgreSql from Elarion.Sql.PostgreSql, AddElarionSqlite from Elarion.Sql.Sqlite): its " +
            "SQL session is the unit of work, with a real database transaction.");
    }

    private sealed class OutermostScope(InMemoryUnitOfWork owner, TimeSpan? lockTimeout) : IUnitOfWorkScope {
        private readonly List<string> _held = [];
        private bool _ended;

        public TimeSpan? LockTimeout => lockTimeout;

        // There is no transaction to join, so every scope stands alone.
        public bool OwnsTransaction => true;

        public async ValueTask LockAsync(IReadOnlyList<string> keys, TimeSpan? timeout, CancellationToken ct) {
            foreach (var key in keys) {
                // Held already by this unit of work: a nested command of the same scope, as PostgreSQL's locks are
                // re-entrant within one transaction.
                if (_held.Contains(key, StringComparer.Ordinal)) continue;

                await owner._locks.AcquireAsync(key, timeout, ct).ConfigureAwait(false);
                _held.Add(key);
            }
        }

        public ValueTask CommitAsync(CancellationToken ct) {
            End();
            return default;
        }

        public ValueTask RollbackAsync(CancellationToken ct) {
            End();
            return default;
        }

        public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask DisposeAsync() {
            End();
            return default;
        }

        // The transaction ends: its locks go, and the unit of work can begin a new outermost scope.
        private void End() {
            if (_ended) return;

            _ended = true;
            foreach (var key in _held) owner._locks.Release(key);
            _held.Clear();
            if (ReferenceEquals(owner._outermost, this)) owner._outermost = null;
        }
    }

    private sealed class NoopScope : IUnitOfWorkScope {
        public static readonly NoopScope Instance = new();

        // There is no transaction to join, so every scope stands alone.
        public bool OwnsTransaction => true;

        public ValueTask CommitAsync(CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackAsync(CancellationToken ct) {
            return default;
        }

        public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask DisposeAsync() {
            return default;
        }
    }
}

/// <summary>
/// The advisory locks of the in-memory unit of work: one gate per key, shared by every scope of a host (a singleton) and
/// dropped when nobody holds or waits for it.
/// </summary>
internal sealed class InMemoryAdvisoryLocks {
    /// <summary>The table of a unit of work constructed without the host's.</summary>
    public static readonly InMemoryAdvisoryLocks Shared = new();

    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    /// <summary>Waits for the lock on <paramref name="key"/>, at most <paramref name="timeout"/> (zero or none: no limit).</summary>
    /// <exception cref="InMemoryLockNotAvailableException">The wait ended with the timeout.</exception>
    public async ValueTask AcquireAsync(string key, TimeSpan? timeout, CancellationToken ct) {
        Gate gate;
        lock (_gates) {
            if (!_gates.TryGetValue(key, out gate!)) _gates[key] = gate = new Gate();
            gate.Users++;
        }

        var acquired = false;
        try {
            var limit = timeout is { } value && value > TimeSpan.Zero ? value : Timeout.InfiniteTimeSpan;
            acquired = await gate.Semaphore.WaitAsync(limit, ct).ConfigureAwait(false);
        }
        finally {
            if (!acquired) Leave(key, gate);
        }

        if (!acquired) throw new InMemoryLockNotAvailableException(key, timeout!.Value);
    }

    /// <summary>Releases the lock on <paramref name="key"/> the caller holds.</summary>
    public void Release(string key) {
        Gate gate;
        lock (_gates) gate = _gates[key];

        gate.Semaphore.Release();
        Leave(key, gate);
    }

    private void Leave(string key, Gate gate) {
        lock (_gates) {
            if (--gate.Users == 0) _gates.Remove(key);
        }
    }

    private sealed class Gate {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }
}

/// <summary>
/// A lock of the in-memory unit of work that was not available within the lock timeout. It carries PostgreSQL's code for
/// a lock that was not available (<c>55P03</c>), so the framework answers it as it answers the database's:
/// <c>concurrency.locked</c> (ADR-0138).
/// </summary>
internal sealed class InMemoryLockNotAvailableException(string key, TimeSpan timeout) : DbException(
    $"The in-memory unit of work waited {timeout.TotalMilliseconds:0} ms for the lock on '{key}', which another unit of " +
    "work holds.") {
    /// <inheritdoc />
    public override string SqlState => "55P03";
}

/// <summary>Whether the host's in-memory unit of work has warned yet: one per host, shared by its scopes.</summary>
internal sealed class InMemoryUnitOfWorkWarning {
    private int _warned;

    /// <summary>Whether the caller is the first to ask, and so the one to warn.</summary>
    public bool TryClaim() {
        return Interlocked.Exchange(ref _warned, 1) == 0;
    }
}
