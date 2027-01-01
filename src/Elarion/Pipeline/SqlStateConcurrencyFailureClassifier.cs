using System.Data.Common;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// The classifier core always asks first (ADR-0138): the SQLSTATE of any <see cref="DbException"/> in the exception's
/// chain. <c>40001</c> is a serialization failure, <c>40P01</c> a deadlock, <c>55P03</c> a lock that was not available.
/// </summary>
/// <remarks>
/// <see cref="DbException.SqlState"/> is in the base library, so core reads PostgreSQL's codes without a reference to
/// Npgsql. The whole chain is walked: EF Core on Npgsql delivers a serialization failure or a deadlock
/// as a <c>DbUpdateConcurrencyException</c> around the <c>PostgresException</c>, which this classifier answers before
/// EF's stale-row classifier can (the database's code before the type), and a retrying execution strategy wraps deeper.
/// </remarks>
internal sealed class SqlStateConcurrencyFailureClassifier : IConcurrencyFailureClassifier {
    public static readonly SqlStateConcurrencyFailureClassifier Instance = new();

    // A chain longer than this is not a provider's wrapping; stop rather than walk a pathological one.
    private const int MaxDepth = 16;

    public ConcurrencyFailureKind? Classify(Exception exception) {
        var depth = 0;
        for (var current = exception; current is not null && depth < MaxDepth; current = current.InnerException, depth++)
            if (current is DbException { SqlState: { } sqlState })
                return sqlState switch {
                    "40001" => ConcurrencyFailureKind.SerializationFailure,
                    "40P01" => ConcurrencyFailureKind.Deadlock,
                    "55P03" => ConcurrencyFailureKind.LockNotAvailable,
                    _ => null
                };

        return null;
    }
}
