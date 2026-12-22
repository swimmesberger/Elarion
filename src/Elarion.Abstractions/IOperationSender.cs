using System.Runtime.CompilerServices;
using Elarion.Abstractions.Results;

namespace Elarion.Abstractions;

/// <summary>
/// A typed send through the way in (ADR-0246): resolves <see cref="IOperation{TRequest, TResponse}"/> with a
/// <see cref="Result{T}"/> response from the scope it was resolved from and calls it, so the scope's user is checked as
/// the caller of the operation. It has the shape of <see cref="IHandlerSender"/>, which sends the handler as the
/// application and checks no caller.
/// </summary>
/// <remarks>
/// <para>
/// Take it in code that holds a request and a scope and serves a caller: a route or a middleware written by hand, the
/// delegate of a delegate route, a transport of its own. Code that runs for the application (a handler, a job, a hosted
/// service, a seed) takes <see cref="IHandlerSender"/>.
/// </para>
/// <para>
/// Only an operation has a way in: for a request whose handler carries no <c>[Operation]</c> the send throws an
/// <see cref="InvalidOperationException"/> that names the request, <c>[Operation]</c> and <see cref="IHandlerSender"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// app.MapPost("/orders/{id}/approve", async (Guid id, IOperationSender sender, CancellationToken ct) =&gt;
///     ElarionHttpResults.ToResult(await sender.SendAsync(new ApproveOrder.Command(id), ct)));
/// </code>
/// </example>
public interface IOperationSender {
    /// <summary>
    /// Resolves <see cref="IOperation{TRequest, TResponse}"/> (with a <c>Result&lt;TResponse&gt;</c> response) from the
    /// scope and calls it, returning its <see cref="Result{T}"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request's handler is no operation, so it has no way in.</exception>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : notnull;

    /// <summary>
    /// Fully inferred send for requests implementing the self-typed marker <see cref="IRequest{TSelf, TResponse}"/>:
    /// both generic arguments are inferred from <paramref name="request"/>. Sends through the same typed resolution as
    /// <see cref="SendAsync{TRequest, TResponse}(TRequest, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request type (inferred).</typeparam>
    /// <typeparam name="TResponse">The success value type (inferred from the marker).</typeparam>
    ValueTask<Result<TResponse>> SendAsync<TRequest, TResponse>(
        IRequest<TRequest, TResponse> request, CancellationToken ct = default)
        where TRequest : notnull, IRequest<TRequest, TResponse> {
        return SendAsync<TRequest, TResponse>((TRequest)request, ct);
    }

    /// <summary>
    /// The send of a command that answers nothing: a plain <see cref="ICommand"/>, handled by an <see cref="IHandler{T}"/>
    /// that answers <see cref="Result"/>. <c>await sender.SendAsync(new ArchiveClient.Command(id), ct)</c> needs no type
    /// arguments and no response type on the command. It is sent
    /// as <see cref="SendAsync{TRequest, TResponse}(TRequest, CancellationToken)"/> of <see cref="Unit"/> is.
    /// </summary>
    /// <remarks>
    /// A command that declares its response (<c>ICommand&lt;TSelf, TResponse&gt;</c>) takes the overload of that marker,
    /// which answers its value: this one has the lower priority. A plain <see cref="ICommand"/> whose handler answers a value
    /// does not say so, and sent this way it finds no handler: the build warns with <c>ELREQ004</c> where it sees that
    /// handler. Declare the response on the command, or name both type arguments.
    /// </remarks>
    /// <typeparam name="TCommand">The command type (inferred).</typeparam>
    /// <exception cref="InvalidOperationException">The command has no way in that answers nothing.</exception>
    [OverloadResolutionPriority(-1)]
    ValueTask<Result> SendAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : notnull, ICommand {
        return PlainCommand.Answer(SendAsync<TCommand, Unit>(command, ct));
    }
}
