using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Pipeline;

/// <summary>
/// The scoped <see cref="IAfterCommit"/>: the work queue the <see cref="AfterCommitDecorator{TRequest,TResponse}"/> of
/// the outermost handler of a scope opens, and runs once that handler succeeded (ADR-0123).
/// </summary>
/// <remarks>
/// <para>
/// The queue that is open is a field of this scoped instance (ADR-0247): a handler sent while another handler of the
/// scope runs joins its queue, and a handler sent into another scope opens its own, because its transaction is its
/// own. A scope serves one flow at a time, so code that sends two handlers at once gives each its own scope; two
/// handlers running at once in one scope share the one queue and its outcome.
/// </para>
/// <para>
/// Work is the application's code (ADR-0246): a handler it sends through <see cref="Abstractions.IHandlerSender"/> is not
/// asked who may call, whoever enqueued the work.
/// </para>
/// </remarks>
public sealed class AfterCommitWork : IAfterCommit {
    private Frame? _open;

    /// <inheritdoc />
    public void Enqueue(Func<CancellationToken, ValueTask> work) {
        ArgumentNullException.ThrowIfNull(work);
        var frame = _open ?? throw new InvalidOperationException(
            "After-commit work can only be enqueued while a handler of this scope runs. Work that runs outside a " +
            "handler, or from inside other after-commit work, has nothing that would run it: dispatch a handler, or " +
            "write durable work (a job, an integration event or a leased-work item).");
        frame.Add(work);
    }

    /// <summary>The queue that is open in this scope, or <see langword="null"/>.</summary>
    internal Frame? OpenFrame => _open;

    /// <summary>Opens a new queue in this scope and returns the one it replaces, to restore later.</summary>
    internal Frame? Open(out Frame opened) {
        var previous = _open;
        opened = new Frame();
        _open = opened;
        return previous;
    }

    /// <summary>Restores the queue that was open before <see cref="Open"/>.</summary>
    internal void Restore(Frame? previous) {
        _open = previous;
    }

    /// <summary>
    /// The length of the open queue, for a stage that may have to discard what is enqueued under it
    /// (<see cref="DiscardTo"/>); 0 when no queue is open.
    /// </summary>
    internal int Mark() {
        return _open?.Count ?? 0;
    }

    /// <summary>
    /// Discards the work enqueued since <paramref name="mark"/> in the open queue: a rolled-back preview runs none of
    /// the work its handler enqueued.
    /// </summary>
    internal void DiscardTo(int mark) {
        _open?.TruncateTo(mark);
    }

    /// <summary>One open queue; the list is allocated on the first enqueue.</summary>
    internal sealed class Frame {
        private List<Func<CancellationToken, ValueTask>>? _work;

        public int Count => _work?.Count ?? 0;

        public void Add(Func<CancellationToken, ValueTask> work) {
            (_work ??= []).Add(work);
        }

        public void TruncateTo(int mark) {
            if (_work is { } work && work.Count > mark)
                work.RemoveRange(mark, work.Count - mark);
        }

        /// <summary>Hands the queued work over and closes the frame, so nothing more can join it.</summary>
        public List<Func<CancellationToken, ValueTask>>? Take() {
            var work = _work;
            _work = null;
            return work;
        }
    }
}
