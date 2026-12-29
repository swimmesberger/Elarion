using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// Asks one connected client and waits for its answer (<see cref="ClientCallAttribute"/>). A call is sent <b>at most
/// once</b> and never kept: a client that is away is not asked when it returns.
/// </summary>
/// <remarks>
/// <para>
/// It knows connections and principals and not what they stand for. Whether the caller may ask this client is for the code
/// that calls to decide.
/// </para>
/// <para>
/// The call refuses to run inside an open transaction, which would stay open for as long as the client thinks: a command
/// that asks a client has <see cref="Pipeline.NoTransactionAttribute"/>, and opens a unit of work of its own for what it
/// writes.
/// </para>
/// <para>
/// A scope that has used the database keeps its connection while it waits, so many callers at once can use up the pool: ask
/// first and read afterwards.
/// </para>
/// <para>
/// An answer is input from outside, as a request is. Check it like one.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// Result&lt;FoundMowers&gt; found = await calls.CallAsync(
///     ClientCallTarget.Connection(connectionId), new ScanForMowers(10), cancellationToken: ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.ClientCalls)]
public interface IClientCalls {
    /// <summary>Asks the client and waits for its answer.</summary>
    /// <typeparam name="TResult">What the client answers; inferred from <paramref name="call"/>.</typeparam>
    /// <param name="target">The connection to ask.</param>
    /// <param name="call">The call with its arguments, at most 16 KB as JSON.</param>
    /// <param name="options">What this caller sets differently.</param>
    /// <param name="cancellationToken">
    /// Ends the wait. A call that has not been sent yet is then not sent; one that has been is not taken back.
    /// </param>
    /// <returns>The answer, or an error with one of the <see cref="ClientCallErrorCodes"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// The caller's unit of work has an open transaction, or no module of the host declares the call.
    /// </exception>
    /// <exception cref="ArgumentException">The arguments are too large, or the time is outside one to 60 seconds.</exception>
    ValueTask<Result<TResult>> CallAsync<TResult>(
        ClientCallTarget target,
        IClientCall<TResult> call,
        ClientCallOptions? options = null,
        CancellationToken cancellationToken = default);
}
