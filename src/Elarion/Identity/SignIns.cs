using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;

namespace Elarion.Identity;

/// <summary>The scoped <see cref="ISignIns"/>: the id goes out with the after-commit work of the handler that runs.</summary>
internal sealed class SignIns(IOpenSignIns open, AfterCommitWork? work = null, IUnitOfWork? unitOfWork = null) : ISignIns {
    public ValueTask ChangedAsync(string userId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        cancellationToken.ThrowIfCancellationRequested();
        if (work?.OpenFrame is { } frame) {
            frame.Add(_ => {
                open.AskAgain(userId);
                return ValueTask.CompletedTask;
            });
            return ValueTask.CompletedTask;
        }

        // Asked now, the checks would still read the state before the commit, and nothing would ask them after it.
        if (unitOfWork is { IsOpen: true })
            throw new InvalidOperationException(
                "A unit of work is open that no handler of this scope owns, so nothing says when it committed. Call "
                + "ISignIns.ChangedAsync after its CommitAsync, or make the change in a handler.");

        open.AskAgain(userId);
        return ValueTask.CompletedTask;
    }
}
