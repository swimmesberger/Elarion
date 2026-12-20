using Elarion.Abstractions.Dispatch;

namespace Elarion.Pipeline;

/// <summary>
/// Marks the code that runs on behalf of the application rather than of a caller: the handler an authorized call
/// entered, an event consumer, a job, a node timer. A handler that this code sends in process is not asked who may
/// call it (ADR-0245): not its operation permission, not what it declares about its callers, no global rule and not the
/// permission ceiling. The call that entered the application was authorized, and what the application does in
/// consequence is its own decision. Only <c>[RequireResource]</c>, which says which record, is still checked, against
/// the user of the scope; a scope without one is refused as unauthorized.
/// </summary>
/// <remarks>
/// <para>
/// The framework begins an application call around the handler an authorization decorator admitted, around every
/// anonymous handler, around the delivery of every event (domain and integration, to a consumer of either form), around
/// a job's, a node timer's, a workflow's and a durable object alarm's run, around every turn of an actor, and around
/// the after-commit work a handler enqueued inside one (<see cref="Elarion.Abstractions.Pipeline.IAfterCommit"/>).
/// Application code begins one only at
/// an entry point of its own that is not a caller: a hosted service that sends commands, for example. Never begin one
/// around code that serves a caller (a minimal-API endpoint that invokes a handler), or that caller skips the
/// operation's permission.
/// </para>
/// <para>
/// The marker flows with the execution context, like <see cref="System.Diagnostics.Activity.Current"/>: it reaches
/// the awaits inside the scope and is gone after it ends.
/// </para>
/// <para>
/// A transport never runs inside one: the dispatch by name and the framework's calls by type leave the application call
/// they were started in (<see cref="Leave"/>), so an operation that code of the application dispatches through them
/// checks who may call as for any caller.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class NightlyCleanup(IServiceScopeFactory scopes) : BackgroundService {
///     protected override async Task ExecuteAsync(CancellationToken ct) {
///         using var call = ApplicationCall.Begin();
///         await using var scope = scopes.CreateAsyncScope();
///         await scope.ServiceProvider.GetRequiredService&lt;IHandlerSender&gt;().SendAsync(new PurgeExpired.Command(), ct);
///     }
/// }
/// </code>
/// </example>
public static class ApplicationCall {
    /// <summary>Whether the current code runs on behalf of the application.</summary>
    public static bool IsActive => ApplicationCallMark.IsActive;

    /// <summary>
    /// Marks the code until the returned scope is disposed as running on behalf of the application.
    /// </summary>
    /// <returns>The scope; disposing it restores the previous state.</returns>
    public static Scope Begin() {
        return new Scope(ApplicationCallMark.Set(true));
    }

    /// <summary>
    /// Leaves the application call for the call of a caller that a transport serves, until the returned scope is
    /// disposed: inside it the handler's pipeline checks who may call, as for a request that arrived on the wire.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A transport is always a caller's entry (ADR-0245). The framework's transports leave the application call
    /// themselves: the dispatch by name (<see cref="Elarion.Abstractions.Dispatch.OperationDispatcher"/>, and with it
    /// the operation wire, MCP, a connection and an agent's tool call), the operation gates, <see cref="OperationInvoker"/>,
    /// <see cref="StreamOperationInvoker"/> (the start and every step of the stream), the connection and gRPC invokers and
    /// the generated HTTP routes. A custom transport that resolves a handler from its scope itself, rather than through
    /// one of these, leaves it around that call.
    /// </para>
    /// <para>
    /// Outside an application call it writes nothing and costs a read. Inside one it clears the mark for the call it
    /// wraps, and disposing the scope restores it, so the code that made the dispatch still runs as the application once
    /// the dispatched call returns. Never leave it around code that runs for the application.
    /// </para>
    /// </remarks>
    /// <returns>The scope; disposing it restores the previous state.</returns>
    public static Scope Leave() {
        return new Scope(ApplicationCallMark.Leave());
    }

    /// <summary>The span of an application call, or of a call that left one; dispose it to end it.</summary>
    public readonly struct Scope : IDisposable {
        private readonly ApplicationCallMark.Scope _mark;

        internal Scope(ApplicationCallMark.Scope mark) {
            _mark = mark;
        }

        /// <inheritdoc />
        public void Dispose() {
            _mark.Dispose();
        }
    }
}
