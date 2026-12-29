using System.ComponentModel;
using Elarion.Abstractions.Queues;
using Elarion.Sql;

namespace Elarion.Queues;

/// <summary>
/// That the message this scope handles is still this run's, as a condition for a statement of a layer above the queue (ADR-0325):
/// the layer asks it in the statement it sends anyway, where <see cref="IMessageContext.EnsureHeldAsync"/> is a statement of its own.
/// Public for the framework's packages; an application calls <see cref="IMessageContext"/>.
/// </summary>
/// <remarks>
/// The condition names the message, the worker that claimed it and the attempt, so it is false for a run whose message another
/// worker took over, and for one whose message runs again. The layer does not know the queue's tables: it splices what it gets here,
/// into a statement on the store the message is in.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class MessageHold {
    private Func<bool, SqlStatement>? _condition;

    /// <summary>True while the message is this run's. It takes no lock and never waits.</summary>
    /// <exception cref="InvalidOperationException">No queue handles a single message in this scope.</exception>
    public SqlStatement Now => Condition(false);

    /// <summary>
    /// True while the message is this run's, and keeps it so until the statement's transaction ends: a worker that takes it over
    /// passes over it until then.
    /// </summary>
    /// <exception cref="InvalidOperationException">No queue handles a single message in this scope.</exception>
    public SqlStatement UntilCommit => Condition(true);

    internal void Begin(Func<bool, SqlStatement> condition) {
        _condition = condition;
    }

    private SqlStatement Condition(bool keep) {
        return _condition is { } condition
            ? condition(keep)
            : throw new InvalidOperationException("MessageHold was asked where no queue handles a message.");
    }
}
