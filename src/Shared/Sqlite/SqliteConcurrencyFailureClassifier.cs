using Elarion.Abstractions.Pipeline;
using Microsoft.Data.Sqlite;

namespace Elarion.Sqlite;

/// <summary>
/// Classifies a busy or locked SQLite database (<c>SQLITE_BUSY</c>, also <c>SQLITE_BUSY_SNAPSHOT</c>, and
/// <c>SQLITE_LOCKED</c>) as <see cref="ConcurrencyFailureKind.LockNotAvailable"/> (ADR-0138).
/// </summary>
/// <remarks>
/// Compiled into <c>Elarion.Sql.Sqlite</c> and <c>Elarion.EntityFrameworkCore.Sqlite</c>, neither of which references
/// the other. Nothing on <c>DbException</c> identifies a busy database: its <c>SqlState</c> is null, its
/// <c>ErrorCode</c> the generic <c>E_FAIL</c> and <c>IsTransient</c> false. So this reads the
/// <see cref="SqliteException"/> itself, anywhere in the chain (EF Core wraps it in a <c>DbUpdateException</c>).
/// Microsoft.Data.Sqlite raises it only after its command timeout, which it spends retrying the busy statement.
/// </remarks>
internal sealed class SqliteConcurrencyFailureClassifier : IConcurrencyFailureClassifier {
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    // A chain longer than this is not a provider's wrapping; stop rather than walk a pathological one.
    private const int MaxDepth = 16;

    public ConcurrencyFailureKind? Classify(Exception exception) {
        var depth = 0;
        for (var current = exception; current is not null && depth < MaxDepth; current = current.InnerException, depth++)
            if (current is SqliteException sqlite)
                // The primary code is the low byte of an extended one (517, SQLITE_BUSY_SNAPSHOT, is 5 + 2 << 8).
                return (sqlite.SqliteErrorCode & 0xFF) is SqliteBusy or SqliteLocked
                       || (sqlite.SqliteExtendedErrorCode & 0xFF) is SqliteBusy or SqliteLocked
                    ? ConcurrencyFailureKind.LockNotAvailable
                    : null;

        return null;
    }
}
