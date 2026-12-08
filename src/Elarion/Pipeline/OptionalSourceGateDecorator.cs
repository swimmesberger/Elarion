using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;

namespace Elarion.Pipeline;

/// <summary>
/// Turns off a handler that reads an optional source (<see cref="OptionalSourceAttribute"/>, ADR-0171) while the
/// application does not compose that module: the call answers <see cref="AppError.NotFound"/> with the generic message a
/// closed feature gate answers, so the response does not say which module is missing. The sources are read off the
/// concrete handler type via <see cref="HandlerMetadata"/>, and whether each is composed off the build's
/// <see cref="ElarionCompositionDescription"/>; the composition is fixed at build time, so the decision is made once,
/// when the chain is built, and never per call. A module that is composed but switched off by configuration counts as
/// composed: it keeps its tables, so the handler keeps reading them.
/// </summary>
/// <remarks>
/// Without a registered description (a host not composed with <c>AddElarion</c>, a bare test container) nothing says a
/// source is composed, so the handler is off: the gate fails closed. The generator places it where the feature gate
/// sits, just inside authorization, so a caller who may not call the handler learns nothing from it.
/// </remarks>
public sealed class OptionalSourceGateDecorator<TRequest, TResponse> : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    // A handler's sources never change, so they are read off its attributes once per concrete handler type.
    private static readonly ConditionalWeakTable<Type, SourcesBox> Cache = new();

    private const string NotFoundMessage = "The requested resource was not found.";

    private readonly IHandler<TRequest, TResponse> _inner;
    private readonly bool _open;

    /// <summary>Creates the gate, deciding once whether every source the handler reads is composed.</summary>
    /// <param name="inner">The handler, or the next decorator.</param>
    /// <param name="metadata">The handler's metadata, whose type declares the sources.</param>
    /// <param name="composition">The build's description of the composition, or <see langword="null"/> when none is registered.</param>
    public OptionalSourceGateDecorator(
        IHandler<TRequest, TResponse> inner,
        HandlerMetadata metadata,
        ElarionCompositionDescription? composition) {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(metadata);
        _inner = inner;
        _open = IsOpen(SourcesOf(metadata.HandlerType), composition);
    }

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        if (_open)
            return _inner.HandleAsync(request, ct);

        // The wire answer stays an opaque not-found; the span says why, for the operator.
        Activity.Current?.SetTag("elarion.optional_source.outcome", "absent");
        return ValueTask.FromResult(TResponse.Failure(AppError.NotFound(NotFoundMessage)));
    }

    private static bool IsOpen(string[] sources, ElarionCompositionDescription? composition) {
        if (sources.Length == 0)
            return true;

        if (composition is null)
            return false;

        foreach (var source in sources) {
            var composed = false;
            foreach (var module in composition.Modules)
                if (string.Equals(module.Name, source, StringComparison.Ordinal)) {
                    composed = true;
                    break;
                }

            if (!composed)
                return false;
        }

        return true;
    }

    private static string[] SourcesOf(Type handlerType) {
        return Cache.GetValue(handlerType, static type => new SourcesBox(type
            .GetCustomAttributes<OptionalSourceAttribute>(false)
            .Select(static attribute => attribute.Module)
            .Where(static module => !string.IsNullOrWhiteSpace(module))
            .Distinct(StringComparer.Ordinal)
            .ToArray())).Value;
    }

    // ConditionalWeakTable requires a reference-type value, so the sources are boxed once per type.
    private sealed class SourcesBox(string[] value) {
        public string[] Value { get; } = value;
    }
}
