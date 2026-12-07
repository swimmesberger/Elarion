using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;

namespace TimeTracking.Api;

/// <summary>The operations this host ran, by handler name: what <see cref="OperationLogDecorator{TRequest,TResponse}"/> records.</summary>
public sealed class OperationLog {
    private readonly ConcurrentQueue<string> _handlers = new();

    /// <summary>The handlers that ran, in order.</summary>
    public IReadOnlyCollection<string> Handlers => _handlers;

    internal void Record(string handler) => _handlers.Enqueue(handler);
}

/// <summary>
/// A host-wide decorator (ADR-0146): declared in the host, it wraps every handler the host composes, those of the
/// module assemblies it only references included. The host's generated bootstrapper constructs it for them; the
/// modules know nothing about it. A host-wide decorator carries no generic constraints, so it fits every request and
/// response type, and it depends only on singletons, because it also wraps singleton handlers.
/// </summary>
[HandlerDecorator(PipelineSlot.Outer, HostWide = true)]
public sealed class OperationLogDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    OperationLog log,
    HandlerMetadata handler
) : IHandler<TRequest, TResponse> {
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        log.Record(handler.HandlerType.Name);
        return inner.HandleAsync(request, ct);
    }
}
