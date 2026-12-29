using Elarion.Abstractions.Dispatch;

namespace Elarion.Abstractions.Caching;

/// <summary>
/// Whether the work of the current scope needs answers that contain every change committed before it asked. An
/// <see cref="IHandlerCache"/> reads it; on a host of several nodes it then first makes sure that this node has heard of
/// every change (ADR-0301).
/// </summary>
/// <remarks>
/// A request needs one when it says so: over HTTP with <c>Cache-Control: no-cache</c> or <c>max-age=0</c>, which a browser's
/// reload and the generated client after a command send. Every other request takes what the node has, which another node's
/// command leaves behind for an instant at most. Work that is no request (a job, an event consumer, an actor, an agent's
/// turn) always needs one, because nobody is there to ask again.
/// </remarks>
public interface ICacheFreshness {
    /// <summary>Whether an answer must contain every change committed before the question.</summary>
    bool MustBeCurrent { get; }
}

/// <summary>
/// What a transport puts into the <see cref="DispatchScopeContext"/> when its caller said whether an answer must be current.
/// Without it a dispatched call takes what the node has.
/// </summary>
/// <param name="MustBeCurrent">Whether an answer must contain every change committed before the call.</param>
public sealed record CacheFreshness(bool MustBeCurrent) {
    /// <summary>The caller needs a current answer.</summary>
    public static CacheFreshness Current { get; } = new(true);
}
