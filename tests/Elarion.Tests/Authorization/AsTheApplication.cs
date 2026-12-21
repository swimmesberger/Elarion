using Elarion.Abstractions.Pipeline;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The one place the tests of spec 0086 stand in for the framework running code for the application, where nothing real
/// runs it without a database (a job's run, a workflow step). Wherever an admitted operation, an event's delivery, an
/// actor's turn or after-commit work can run the code, a test uses that instead.
/// </summary>
internal static class AsTheApplication {
    /// <summary>Runs <paramref name="code"/> as the framework runs the application's code: inside an application call.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> code) {
        ArgumentNullException.ThrowIfNull(code);
        using var call = ApplicationCall.Begin();
        return await code();
    }
}
