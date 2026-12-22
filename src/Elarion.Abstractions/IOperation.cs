namespace Elarion.Abstractions;

/// <summary>
/// The way in to an operation (ADR-0246): the handler's pipeline as a caller reaches it, the same stages in the same
/// order as <see cref="IHandler{TRequest, TResponse}"/>, with the check of who may call in the place of authorization.
/// A transport resolves it; the application's own code resolves the handler.
/// </summary>
/// <remarks>
/// <para>
/// The generated registration of a handler that carries <c>[Operation]</c> registers both: the handler, which checks
/// only the resource rules (<c>[RequireResource]</c>), and the way in, which checks the operation permission, what the
/// operation declares about its callers, the global rules and the permission ceiling. A handler without
/// <c>[Operation]</c>, and a handler registered by hand, has no way in, so no caller can reach it.
/// </para>
/// <para>
/// A transport of its own resolves this from the scope it serves the caller in and calls it; it needs nothing else to
/// say that a caller is calling. <see cref="IOperationSender"/> does the same for code that holds a request and a scope.
/// </para>
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type, the <see cref="Result{T}"/> a transport reads.</typeparam>
/// <example>
/// <code>
/// await using var scope = services.CreateDispatchScope(context);
/// var operation = scope.ServiceProvider.GetRequiredService&lt;IOperation&lt;GetClient.Query, Result&lt;Client&gt;&gt;&gt;();
/// var result = await operation.HandleAsync(query, ct); // the caller of the scope is checked
/// </code>
/// </example>
public interface IOperation<in TRequest, TResponse> {
    /// <summary>Checks who may call, then runs the operation's pipeline and returns its response.</summary>
    ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct);
}
