using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Tests.WayIn;

// The operations and handlers the tests of spec 0088 resolve in both ways: as the handler the application runs and as
// the way in a transport resolves. The build writes both registrations, as for an application's module, and the probes
// below sit in the three slots of every pipeline of the module, so a test sees which stages ran, and in which order.

/// <summary>The module of the operations and handlers the tests of spec 0088 resolve.</summary>
[AppModule("WayInTests")]
public static partial class WayInTestsModule;

/// <summary>What ran in the pipelines of this module, in order: the probes of the slots and the handlers.</summary>
public sealed class WayInStages {
    private readonly ConcurrentQueue<string> _seen = new();

    /// <summary>Every entry, in the order it was recorded.</summary>
    public IReadOnlyList<string> Seen => [.. _seen];

    /// <summary>The metadata the Outer probe was built with, by handler type.</summary>
    public ConcurrentDictionary<Type, HandlerMetadata> Metadata { get; } = new();

    /// <summary>Records <paramref name="entry"/>.</summary>
    public void Add(string entry) {
        _seen.Enqueue(entry);
    }

    /// <summary>Forgets what was recorded, so a test can compare two calls.</summary>
    public void Clear() {
        _seen.Clear();
    }
}

/// <summary>The probe of the Outer slot: every call, a refused one included, with its outcome.</summary>
[HandlerDecorator(PipelineSlot.Outer)]
public sealed class OuterProbe<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner, WayInStages stages, HandlerMetadata handler) : IHandler<TRequest, TResponse> {
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        stages.Metadata[handler.HandlerType] = handler;
        stages.Add("outer " + handler.HandlerType.Name);
        var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        stages.Add("outer " + handler.HandlerType.Name + " "
                   + (ResultInspection.TryGetError(response, out var error) ? error.Kind.ToString() : "ok"));
        return response;
    }
}

/// <summary>The probe of the Admitted slot: a call every check passed.</summary>
[HandlerDecorator(PipelineSlot.Admitted)]
public sealed class AdmittedProbe<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner, WayInStages stages, HandlerMetadata handler) : IHandler<TRequest, TResponse> {
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        stages.Add("admitted " + handler.HandlerType.Name);
        return inner.HandleAsync(request, ct);
    }
}

/// <summary>The probe of the Inner slot: next to the handler.</summary>
[HandlerDecorator(PipelineSlot.Inner)]
public sealed class InnerProbe<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner, WayInStages stages, HandlerMetadata handler) : IHandler<TRequest, TResponse> {
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        stages.Add("inner " + handler.HandlerType.Name);
        return inner.HandleAsync(request, ct);
    }
}

/// <summary>The probe of the Outer slot of a stream: every start, a refused one included, with its outcome.</summary>
[HandlerDecorator(PipelineSlot.Outer)]
public sealed class StreamOuterProbe<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner, WayInStages stages, StreamHandlerMetadata handler)
    : IStreamHandler<TRequest, TItem> {
    public async ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        stages.Add("outer " + handler.HandlerType.Name);
        var start = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        stages.Add("outer " + handler.HandlerType.Name + " " + (start.IsSuccess ? "ok" : start.Error.Kind.ToString()));
        return start;
    }
}

/// <summary>An audited operation with its operation permission, <c>wayIn.guarded</c>.</summary>
[Operation("wayIn.guarded")]
[Auditable]
public sealed class Guarded(WayInStages stages) : IHandler<Guarded.Command, Result<string>> {
    public sealed record Command : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        stages.Add("handler " + nameof(Guarded));
        return ValueTask.FromResult(Result<string>.Success("guarded ran"));
    }
}

/// <summary>An operation that admits every caller.</summary>
[Operation("wayIn.open")]
[AllowAnonymous]
public sealed class Open(WayInStages stages) : IHandler<Open.Query, Result<string>> {
    public sealed record Query : IQuery;

    public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
        stages.Add("handler " + nameof(Open));
        return ValueTask.FromResult(Result<string>.Success("open ran"));
    }
}

/// <summary>A handler that is no operation: the application sends it, and it has no way in.</summary>
public sealed class Chore(WayInStages stages) : IHandler<Chore.Command, Result<string>> {
    public sealed record Command : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        stages.Add("handler " + nameof(Chore));
        return ValueTask.FromResult(Result<string>.Success("chore ran"));
    }
}

/// <summary>A stream operation with its operation permission, <c>wayIn.feed</c>.</summary>
[Operation("wayIn.feed")]
public sealed class Feed(WayInStages stages) : IStreamHandler<Feed.Request, string> {
    public sealed record Request;

    public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
        stages.Add("handler " + nameof(Feed));
        return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
    }

    private static async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return "fed";
    }
}

/// <summary>A stream handler that is no operation, with no way in.</summary>
public sealed class ChoreFeed(WayInStages stages) : IStreamHandler<ChoreFeed.Request, string> {
    public sealed record Request;

    public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
        stages.Add("handler " + nameof(ChoreFeed));
        return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
    }

    private static async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return "chore fed";
    }
}
