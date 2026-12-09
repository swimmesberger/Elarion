namespace Elarion.Abstractions.Modules;

/// <summary>
/// The module code that runs now (ADR-0172): the type of the handler, stream handler, scheduled job, event consumer,
/// actor, connection handler or migration step whose module the
/// statements of the scoped SQL session act for. A host that enforces module boundaries in the database (PostgreSQL:
/// <c>UsePostgreSql(…).EnforceModuleBoundaries()</c>) gives every module with a schema a database role of its own, and
/// the session takes on the role of the module this type belongs to, by the membership rule of the module's migration
/// stream; code in no module, or of a type that belongs to no such module, runs under the application's role.
/// </summary>
/// <remarks>
/// <para>
/// The handler and stream handler pipelines enter it around every handler and every step of a stream, the scheduler
/// around every job run, the event buses around every consumer, an actor around its activation, turns and deactivation,
/// a connection around its handler and each connection observer, the migration runner around a code step and
/// <c>db seed</c> around a seed, only while the host tracks module code (<see cref="ModuleCodeTracking"/> is
/// registered). A call
/// through a module contract enters it too: a module's <c>[Service]</c> registered under a module contract is resolved
/// through a generated forwarder that enters the implementation's type around every call, so the callee runs as its own
/// module, whether it forwards to its handlers or reaches the database itself, and the caller is its own module again
/// once the call returns. A module's hosted service (a <c>[Service]</c> that is an <c>IHostedService</c> or a
/// <c>BackgroundService</c>) runs as its module's code too, from its start to its stop, and so does the work it starts
/// (ADR-0181). Code that none of these starts (a hosted service the host registers by hand, a thread of its own, a
/// test) enters it by hand; until it does, it runs as the application.
/// </para>
/// <para>
/// The value flows with the execution context, like <see cref="System.Diagnostics.Activity.Current"/>: it reaches the
/// awaits inside the scope and is gone after it ends.
/// </para>
/// </remarks>
/// <example>
/// A loop the host registers by hand, not through <c>[Service]</c>:
/// <code>
/// internal sealed class DraftSweeper(IServiceScopeFactory scopes) : BackgroundService {
///     protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
///         using var code = ModuleCode.Enter(typeof(DraftSweeper));
///         await using var scope = scopes.CreateAsyncScope();
///         var session = scope.ServiceProvider.GetRequiredService&lt;ISqlSession&gt;();
///         await session.ExecuteAsync($"DELETE FROM billing.drafts WHERE created &lt; now() - interval '30 days'", stoppingToken);
///     }
/// }
/// </code>
/// </example>
public static class ModuleCode {
    private static readonly AsyncLocal<Type?> CurrentType = new();

    /// <summary>The type of the module code that runs now, or <see langword="null"/> outside any.</summary>
    public static Type? Current => CurrentType.Value;

    /// <summary>Marks the code until the returned scope is disposed as the code of <paramref name="code"/>'s module.</summary>
    /// <param name="code">A type of the module: the handler, the job, the consumer, the contract implementation.</param>
    /// <returns>The scope; disposing it restores the code that ran before.</returns>
    public static Scope Enter(Type code) {
        ArgumentNullException.ThrowIfNull(code);
        var previous = CurrentType.Value;
        CurrentType.Value = code;
        return new Scope(previous, true);
    }

    /// <summary>
    /// <see cref="Enter"/> when the host tracks module code (<paramref name="services"/> holds
    /// <see cref="ModuleCodeTracking"/>) and <paramref name="code"/> is known; otherwise a scope that changes nothing, so a
    /// host that does not enforce module boundaries pays nothing.
    /// </summary>
    /// <param name="services">The provider of the scope the code runs in.</param>
    /// <param name="code">The type of the code that is about to run, when known.</param>
    /// <returns>The scope; disposing it restores the code that ran before.</returns>
    public static Scope EnterIfTracked(IServiceProvider services, Type? code) {
        ArgumentNullException.ThrowIfNull(services);
        return code is not null && services.GetService(typeof(ModuleCodeTracking)) is not null
            ? Enter(code)
            : default;
    }

    /// <summary>The span of module code; dispose it to end it.</summary>
    public readonly struct Scope : IDisposable {
        private readonly Type? _previous;
        private readonly bool _entered;

        internal Scope(Type? previous, bool entered) {
            _previous = previous;
            _entered = entered;
        }

        /// <inheritdoc />
        public void Dispose() {
            if (_entered) CurrentType.Value = _previous;
        }
    }
}

/// <summary>
/// Registered as a singleton by a host that enforces module boundaries in the database (ADR-0172): the generated handler
/// pipeline, the scheduler and the event buses enter <see cref="ModuleCode"/> only while it is registered, so a host
/// without it runs exactly as before.
/// </summary>
public sealed class ModuleCodeTracking {
    /// <summary>The one instance.</summary>
    public static ModuleCodeTracking Instance { get; } = new();

    private ModuleCodeTracking() {
    }
}
