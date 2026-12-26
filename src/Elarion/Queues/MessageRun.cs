using System.ComponentModel;
using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>
/// The scoped <see cref="IMessageContext"/> (ADR-0268): it answers "no message" until a queue starts a run in its scope.
/// Called by a queue's worker; an application injects <see cref="IMessageContext"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class MessageRun : IMessageContext {
    private object? _request;
    private Func<CancellationToken, ValueTask>? _complete;
    private Func<CancellationToken, ValueTask>? _hold;
    private Guid? _messageId;
    private Guid? _part;

    /// <summary>What a layer keeps of the response of the dispatched request, or <see langword="null"/>.</summary>
    internal IResponseSink? Responses { get; set; }

    /// <inheritdoc />
    public Guid? MessageId => _part ?? _messageId;

    /// <inheritdoc />
    public int Attempt { get; private set; }

    /// <summary>Whether the messages ended in the last run of the handler's transaction.</summary>
    public bool CompletedInTransaction { get; private set; }

    /// <summary>
    /// Whether the handler ended them itself (<see cref="IMessageContext.CompleteAsync"/>), in a transaction that may have
    /// rolled back since.
    /// </summary>
    public bool CompletedByHandler { get; private set; }

    /// <summary>
    /// Whether a test runs what is due (<c>host.Queues.RunDueAsync()</c>), so a layer may check there what costs too much
    /// in production.
    /// </summary>
    public bool IsTestDrain { get; set; }

    /// <summary>Starts the run of one message or a batch.</summary>
    /// <param name="request">
    /// What the queue dispatches next: the instance the completion stage recognises, or a layer's <see cref="IRequestEnvelope"/>
    /// around it.
    /// </param>
    /// <param name="messageId">The id of the one message, or <see langword="null"/> for a batch.</param>
    /// <param name="attempt">The attempt, starting at 1.</param>
    /// <param name="complete">Ends the messages on the scope's session; throws when they belong to another worker now.</param>
    /// <param name="hold">Keeps the messages this run's until the session's transaction ends; throws when they are not.</param>
    /// <exception cref="InvalidOperationException">The scope already handles a message.</exception>
    public void Begin(object request, Guid? messageId, int attempt, Func<CancellationToken, ValueTask> complete,
        Func<CancellationToken, ValueTask> hold) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(complete);
        if (_request is not null) throw new InvalidOperationException("This scope already handles a message; a run needs a scope of its own.");

        _request = request is IRequestEnvelope envelope ? envelope.Request : request;
        _complete = complete;
        _hold = hold;
        _messageId = messageId;
        Attempt = attempt;
    }

    /// <summary>
    /// Makes <see cref="IMessageContext"/> answer <paramref name="id"/> until the answer is disposed: for a layer whose one
    /// message runs several handlers, each with an id of its own. None of them ends the message.
    /// </summary>
    /// <exception cref="InvalidOperationException">No message runs, or another part has not ended.</exception>
    public IDisposable EnterPart(Guid id) {
        if (_request is null) throw new InvalidOperationException("This scope handles no message.");
        if (_part is not null) throw new InvalidOperationException("Another part of this message has not ended: they run one after the other.");

        _part = id;
        return new Part(this);
    }

    private sealed class Part(MessageRun run) : IDisposable {
        public void Dispose() {
            run._part = null;
        }
    }

    internal bool IsDispatched(object? request) {
        // A struct, as an event may be one, is boxed anew on its way to the handler.
        return _request is not null && (ReferenceEquals(_request, request) || _request is ValueType && _request.Equals(request));
    }

    // The handler's transaction may run more than once (ADR-0147): what an earlier run said does not count.
    internal void StartTransactionRun() {
        CompletedInTransaction = false;
        (_request as IMessageBatch)?.ClearFailures();
    }

    internal async ValueTask CompleteAsync(CancellationToken ct) {
        await _complete!(ct).ConfigureAwait(false);
        CompletedInTransaction = true;
    }

    /// <inheritdoc />
    async ValueTask IMessageContext.CompleteAsync(CancellationToken ct) {
        if (_complete is null)
            throw new InvalidOperationException("IMessageContext.CompleteAsync was called where no queue handles a message.");
        if (_part is not null) return; // The layer ends the message, once all of its parts ran.

        await _complete(ct).ConfigureAwait(false);
        CompletedByHandler = true;
    }

    /// <inheritdoc />
    ValueTask IMessageContext.EnsureHeldAsync(CancellationToken ct) {
        return _hold is { } hold
            ? hold(ct)
            : throw new InvalidOperationException("IMessageContext.EnsureHeldAsync was called where no queue handles a message.");
    }
}

/// <summary>
/// A layer's request with what the layer keeps beside it: the handler gets <see cref="Request"/>, and the ends of the
/// message get the envelope (<see cref="MessageEnd.Request"/>).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRequestEnvelope {
    /// <summary>What the handler gets.</summary>
    object Request { get; }
}

/// <summary>Told of the response of a dispatched request that succeeded, before its message ends.</summary>
internal interface IResponseSink {
    void Answered<TResponse>(TResponse response);
}
