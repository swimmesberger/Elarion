using System.Transactions;
using Elarion.Abstractions.Coordination;

namespace Elarion.Coordination;

/// <summary>
/// The <see cref="ICommitHints"/> of a scope without a SQL session. There is no transaction to wait for, so a hint is sent at
/// once; within a <see cref="TransactionScope"/> it is sent when that completes.
/// </summary>
internal sealed class DirectCommitHints(INodeHints hints) : ICommitHints {
    /// <inheritdoc />
    public async ValueTask SendAsync(string channel, string text, CancellationToken cancellationToken = default) {
        if (Transaction.Current is { } ambient) {
            ambient.TransactionCompleted += (_, completed) => {
                if (completed.Transaction?.TransactionInformation.Status != TransactionStatus.Aborted) hints.Send(channel, text);
            };
            return;
        }

        await hints.SendAsync(channel, text).ConfigureAwait(false);
        if (hints.ReachesOtherNodes) await hints.CatchUpAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void SendAfterCommit(string channel, string text) {
        hints.Send(channel, text);
    }

    /// <inheritdoc />
    public IDisposable BeforeEachCommit(Func<CancellationToken, ValueTask> work) {
        ArgumentNullException.ThrowIfNull(work);
        return Nothing.Instance;
    }

    // Nothing commits here, so there is nothing to run before it.
    private sealed class Nothing : IDisposable {
        public static readonly Nothing Instance = new();

        public void Dispose() {
        }
    }
}
