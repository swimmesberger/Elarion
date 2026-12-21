namespace Elarion.Abstractions.Pipeline;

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
/// It is a contract (ADR-0245, point 13): the packages that reference these contracts only (the actor runtime) enter it
/// as Elarion core does.
/// </para>
/// <para>
/// The framework begins an application call around the handler an authorization decorator admitted, around every
/// anonymous handler, around the delivery of every event (domain and integration, to a consumer of either form), around
/// a job's, a node timer's, a workflow's and a durable object alarm's run, around every turn of an actor, and around
/// application code that it runs itself: a buffer's flush, a reaction to a client-event subscription or to a
/// connection, a session snapshot contribution, a seed and a code migration. Work that an operation hands the framework
/// to run after the handler returned (its after-commit work, the content of a streamed file) runs as the code that
/// created it ran. Application code begins one only at an entry point of its own that is not a caller: a hosted service
/// that sends commands, for example. Never begin one around code that serves a caller (a minimal-API endpoint that
/// invokes a handler), or that caller skips the operation's permission.
/// </para>
/// <para>
/// The mark flows with the execution context, like <see cref="System.Diagnostics.Activity.Current"/>: it reaches the
/// awaits inside the scope and is gone after it ends. A timer or a task that code starts inherits the mark of the code
/// that started it; the framework starts its own with the flow suppressed and sets the mark where it runs application
/// code.
/// </para>
/// <para>
/// A transport does not read it: the dispatch by name and the framework's calls by type call an operation through its
/// way in, <see cref="IOperation{TRequest,TResponse}"/> (ADR-0246), which checks who may call wherever it is called
/// from, inside an application call too.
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
    private static readonly AsyncLocal<bool> Active = new();

    /// <summary>Whether the current code runs on behalf of the application.</summary>
    public static bool IsActive => Active.Value;

    /// <summary>
    /// Marks the code until the returned scope is disposed as running on behalf of the application.
    /// </summary>
    /// <returns>The scope; disposing it restores the previous state.</returns>
    public static Scope Begin() {
        return Set(true);
    }

    // Beginning a call inside one writes nothing and gives a scope whose disposal writes nothing.
    private static Scope Set(bool active) {
        if (Active.Value == active) return default;

        Active.Value = active;
        return new Scope(true, !active);
    }

    /// <summary>The span of an application call; dispose it to end it.</summary>
    public readonly struct Scope : IDisposable {
        private readonly bool _changed;
        private readonly bool _previous;

        internal Scope(bool changed, bool previous) {
            _changed = changed;
            _previous = previous;
        }

        /// <inheritdoc />
        public void Dispose() {
            if (_changed) Active.Value = _previous;
        }
    }
}
