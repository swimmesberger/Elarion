namespace Elarion.Threading;

/// <summary>
/// Starts what a framework component runs for itself (a timer, a loop) without the execution context of the code that
/// happened to create it, compiled into each package that starts one. Whatever flows with that context (the application
/// call, an activity, a tenant, the after-commit queue) is the creator's, not the component's: a timer created inside
/// an operation must not run every later callback as that operation, and one created at start-up must not differ from
/// it (spec 0086, FR-042). The component sets what its own work needs itself, such as <c>ApplicationCall.Begin()</c>
/// around the application's delegate.
/// </summary>
internal static class OwnFlow {
    /// <summary>Runs <paramref name="start"/> with the flow of the execution context suppressed.</summary>
    /// <param name="start">Creates the timer or starts the task.</param>
    public static T Start<T>(Func<T> start) {
        return Start(start, static start => start());
    }

    /// <summary>Runs <paramref name="start"/> with the flow of the execution context suppressed.</summary>
    /// <param name="state">What <paramref name="start"/> needs, so the call allocates no closure.</param>
    /// <param name="start">Creates the timer or starts the task.</param>
    public static T Start<TState, T>(TState state, Func<TState, T> start) {
        // SuppressFlow throws when the flow is suppressed already, as it is inside another component's start.
        if (ExecutionContext.IsFlowSuppressed()) return start(state);

        using (ExecutionContext.SuppressFlow())
            return start(state);
    }
}
