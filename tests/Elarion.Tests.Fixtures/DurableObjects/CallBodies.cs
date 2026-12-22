using System.Collections.Concurrent;
using Elarion.Abstractions;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The code a test runs as a call of a test object. A method of an object takes values, not a delegate (ELDUR002), so the
/// test's body waits here under an id for as long as the call it was passed to, and the object runs the body of the id it
/// gets. A call that runs again after a conflict finds the same body.
/// </summary>
public static class CallBodies {
    private static readonly ConcurrentDictionary<Guid, Delegate> Bodies = new();

    /// <summary>Runs <paramref name="call"/> with the id of <paramref name="body"/>, which stays known until it ends.</summary>
    public static async ValueTask<Result> WithAsync<TCall>(Func<TCall, ValueTask<Result>> body,
        Func<Guid, ValueTask<Result>> call) {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(call);
        var id = Guid.CreateVersion7();
        Bodies[id] = body;
        try {
            return await call(id);
        } finally {
            Bodies.TryRemove(id, out _);
        }
    }

    /// <summary>Runs the body known under <paramref name="id"/> with what the call sees.</summary>
    public static ValueTask<Result> Run<TCall>(Guid id, TCall call) {
        return Bodies.TryGetValue(id, out var body)
            ? ((Func<TCall, ValueTask<Result>>)body)(call)
            : throw new InvalidOperationException($"No test body is known under '{id}': its call has ended.");
    }
}

/// <summary>The calls of the test objects that run a test's body, as the tests write them.</summary>
public static class TestObjectCalls {
    public static ValueTask<Result> RunAsync(this ICounter counter, Func<CounterCall, ValueTask<Result>> body,
        CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(counter);
        return CallBodies.WithAsync(body, id => counter.RunAsync(id, ct));
    }

    public static ValueTask<Result> PeekAsync(this ICounter counter, Func<CounterCall, ValueTask<Result>> body,
        CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(counter);
        return CallBodies.WithAsync(body, id => counter.PeekAsync(id, ct));
    }

    public static ValueTask<Result> RunAsync(this IPairing pairing, Func<PairingCall, ValueTask<Result>> body,
        CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(pairing);
        return CallBodies.WithAsync(body, id => pairing.RunAsync(id, ct));
    }
}
