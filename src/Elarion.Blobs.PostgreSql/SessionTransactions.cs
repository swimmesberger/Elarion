using System.Data;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Npgsql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>Runs a store operation of several statements so that all of it lands or none of it does.</summary>
internal static class SessionTransactions {
    private const string Savepoint = "elarion_blobs";

    /// <summary>
    /// Runs <paramref name="operation"/> in a unit of work of its own when no transaction is open, and otherwise in the
    /// caller's transaction behind a savepoint. A failure takes back what the operation wrote and nothing else, so a
    /// caller that catches it and commits keeps what was stored before.
    /// </summary>
    /// <remarks>
    /// A savepoint of the store's own rather than a nested unit of work: committing one of those first saves the tracked
    /// changes of every enlisted EF Core context, which the handler may still be building.
    /// </remarks>
    public static async Task<T> RunAtomicallyAsync<T>(
        this ISqlSession session,
        IUnitOfWork unitOfWork,
        Func<Task<T>> operation,
        CancellationToken cancellationToken) {
        if (session.CurrentTransaction is null) {
            var unit = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false);
            await using (unit.ConfigureAwait(false)) {
                var result = await operation().ConfigureAwait(false);
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
        }

        // Taken before the savepoint: the session sets the role and the tenant of the code that runs on it, and rolling
        // back to a savepoint would undo a setting made after it without the session noticing.
        var connection = await session.GetNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = (NpgsqlTransaction)session.CurrentTransaction;
        await transaction.SaveAsync(Savepoint, cancellationToken).ConfigureAwait(false);
        try {
            var result = await operation().ConfigureAwait(false);
            await transaction.ReleaseAsync(Savepoint, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch {
            try {
                // The caller's token may be what ended the operation; the savepoint must be taken back all the same.
                await transaction.RollbackAsync(Savepoint, CancellationToken.None).ConfigureAwait(false);
            }
            catch when (connection.State != ConnectionState.Open) {
                // The connection broke and the server rolled the whole transaction back: report what broke it.
            }

            throw;
        }
    }
}
