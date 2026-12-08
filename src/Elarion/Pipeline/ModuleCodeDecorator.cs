using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// Runs a handler as the code of its module (<see cref="ModuleCode"/>, ADR-0172), so the statements of the scoped SQL
/// session take on the database role of the handler's module while the host enforces module boundaries. The generator
/// attaches it just inside observability, around every other stage, when the host tracks module code
/// (<see cref="ModuleCodeTracking"/>); a handler called in process through another module's contract switches to its
/// own module and back when it returns. A contract implemented by a plain <c>[Service]</c> needs no handler for that: the
/// generated forwarder registered in front of it enters the implementation's module code the same way.
/// </summary>
/// <remarks>
/// It wraps the inner call without an <c>async</c> state machine: the value is set before the inner handler starts, so
/// every continuation of it carries the value, and restored as soon as the inner handler returns its task, so the
/// caller's code after the call runs as the caller's module again.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="inner">The handler, or the next decorator.</param>
/// <param name="metadata">The handler's metadata, whose type is the module code.</param>
public sealed class ModuleCodeDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    HandlerMetadata metadata) : IHandler<TRequest, TResponse> {
    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        using var code = ModuleCode.Enter(metadata.HandlerType);
        return inner.HandleAsync(request, ct);
    }
}
