namespace Elarion.Pipeline;

/// <summary>
/// Marks the code that runs on behalf of the application rather than of a caller: the handler an authorized call
/// entered, an event consumer, a job, a node timer. A handler that this code calls in process carries no implicit
/// requirement (ADR-0141): the call that entered the application was authorized, and what the application does
/// in consequence is its own decision. A requirement the called handler declares is still checked.
/// </summary>
/// <remarks>
/// <para>
/// The framework begins an application call around the handler an authorization decorator admitted, around every
/// event consumer and anonymous handler, and around a job's or a node timer's run. Application code begins one only at
/// an entry point of its own that is not a caller: a hosted service that sends commands, for example. Never begin one
/// around code that serves a caller (a minimal-API endpoint that invokes a handler), or that caller skips the
/// operation's permission.
/// </para>
/// <para>
/// The marker flows with the execution context, like <see cref="System.Diagnostics.Activity.Current"/>: it reaches
/// the awaits inside the scope and is gone after it ends.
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
        var previous = Active.Value;
        Active.Value = true;
        return new Scope(previous);
    }

    /// <summary>The span of an application call; dispose it to end the call.</summary>
    public readonly struct Scope : IDisposable {
        private readonly bool _previous;

        internal Scope(bool previous) {
            _previous = previous;
        }

        /// <inheritdoc />
        public void Dispose() {
            Active.Value = _previous;
        }
    }
}
