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
/// The queue that is open is an <see cref="AsyncLocal{T}"/> frame naming the instance that opened it. A frame flows
/// into the handlers a running handler dispatches, but not between sibling tasks, so two messages dispatched
/// concurrently on one reused connection scope keep separate queues; and a handler dispatched into another scope opens
/// its own, because its transaction is its own.
/// </para>
/// <para>
/// Work runs as the code that enqueued it ran (spec 0086, FR-019). Work enqueued inside an
/// <see cref="ApplicationCall"/> (the code of a handler, which runs only inside one) runs inside one, although the
/// after-commit stage runs it after the authorization slot that began the call has returned; work enqueued outside one
/// (by a decorator in the outer slot, which runs for every caller, a refused one included) runs as it was enqueued.
/// </para>
/// </remarks>
public sealed class AfterCommitWork : IAfterCommit {
    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    /// <inheritdoc />
    public void Enqueue(Func<CancellationToken, ValueTask> work) {
        ArgumentNullException.ThrowIfNull(work);
        var frame = OwnFrame() ?? throw new InvalidOperationException(
            "After-commit work can only be enqueued while a handler of this scope runs. Work that runs outside a " +
            "handler, or from inside other after-commit work, has nothing that would run it: dispatch a handler, or " +
            "write durable work (an outbox message or a leased-work item).");
        frame.Add(ApplicationCall.IsActive ? AsApplication(work) : work);
    }

    // The work of a handler runs on behalf of the application, as the handler did: the application call that the
    // authorization slot began has ended by the time the after-commit stage runs the queue.
    private static Func<CancellationToken, ValueTask> AsApplication(Func<CancellationToken, ValueTask> work) {
        return async ct => {
            using var call = ApplicationCall.Begin();
            await work(ct).ConfigureAwait(false);
        };
    }

    /// <summary>The frame this instance opened and that flows to the caller, or <see langword="null"/>.</summary>
    internal Frame? OwnFrame() {
        return CurrentFrame.Value is { } frame && ReferenceEquals(frame.Owner, this) ? frame : null;
    }

    /// <summary>Opens a new frame for this instance and returns the one it replaces, to restore later.</summary>
    internal Frame? Open(out Frame opened) {
        var previous = CurrentFrame.Value;
        opened = new Frame(this);
        CurrentFrame.Value = opened;
        return previous;
    }

    /// <summary>Restores the frame that was current before <see cref="Open"/>.</summary>
    internal static void Restore(Frame? previous) {
        CurrentFrame.Value = previous;
    }

    /// <summary>
    /// The length of the open queue, for a decorator that may have to discard what is enqueued under it
    /// (<see cref="DiscardTo"/>); 0 when no queue is open.
    /// </summary>
    internal static int Mark() {
        return CurrentFrame.Value?.Count ?? 0;
    }

    /// <summary>
    /// Discards the work enqueued since <paramref name="mark"/> in the open queue: a rolled-back preview runs none of
    /// the work its handler enqueued.
    /// </summary>
    internal static void DiscardTo(int mark) {
        CurrentFrame.Value?.TruncateTo(mark);
    }

    /// <summary>One open queue; the list is allocated on the first enqueue.</summary>
    internal sealed class Frame(AfterCommitWork owner) {
        private List<Func<CancellationToken, ValueTask>>? _work;

        public AfterCommitWork Owner { get; } = owner;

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
