using System.Transactions;
using Elarion.Abstractions.Coordination;

namespace Elarion.Coordination;

/// <summary>
/// What waits for the end of a <see cref="TransactionScope"/>. Compiled into the core and into the SQL tier, whose
/// <see cref="ICommitHints"/> both have to hold back what such a scope may still roll back, and into the packages that wake a
/// loop of their own node once a transaction ended.
/// </summary>
internal static class AmbientCommit {
    /// <summary>Sends the hint once the ambient transaction has committed; <see langword="false"/> when there is none.</summary>
    public static bool TrySend(INodeHints hints, string channel, string text) {
        if (Transaction.Current is not { } ambient) return false;

        ambient.TransactionCompleted += (_, completed) => {
            // One whose outcome nobody knows counts as committed: to look again for nothing does no harm.
            if (completed.Transaction?.TransactionInformation.Status != TransactionStatus.Aborted) hints.Send(channel, text);
        };
        return true;
    }

    /// <summary>
    /// Does it once the ambient transaction has ended, however it did; nothing when there is none. For what costs a look at most
    /// when the transaction rolled back.
    /// </summary>
    public static void Afterwards<T>(T state, Action<T> then) {
        // Without one, which is the usual case, nothing is allocated.
        if (Transaction.Current is { } ambient) Hook(ambient, state, then);
    }

    /// <summary>
    /// Wakes somebody now, for a change that was written without a transaction of the session, and once more when a
    /// <see cref="TransactionScope"/> around it ends.
    /// </summary>
    public static void WakeNow<T>(T state, Action<T> wake) {
        wake(state);
        Afterwards(state, wake);
    }

    private static void Hook<T>(Transaction ambient, T state, Action<T> then) {
        ambient.TransactionCompleted += (_, _) => then(state);
    }
}
