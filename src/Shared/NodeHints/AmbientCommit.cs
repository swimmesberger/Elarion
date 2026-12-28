using System.Transactions;
using Elarion.Abstractions.Coordination;

namespace Elarion.Coordination;

/// <summary>
/// Hints that wait for a <see cref="TransactionScope"/>, compiled into the core and into the SQL tier, whose
/// <see cref="ICommitHints"/> both have to hold back what such a scope may still roll back.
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
}
