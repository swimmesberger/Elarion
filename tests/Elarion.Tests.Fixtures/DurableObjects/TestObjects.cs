using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;

namespace Elarion.Tests.DurableObjects;

// The test objects of spec 0074. The build writes their interfaces (ICounter, IPairing, IDrawing), handles and
// descriptors, and the JSON metadata of their states, the polymorphic Shape included; a test runs code of its own as a
// call of an object through a body it passes (CallBodies), since a method takes values and no delegate (ELDUR002).

/// <summary>The state of <see cref="Counter"/>.</summary>
public sealed record CounterState(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("note")] string? Note = null);

/// <summary>What a test's body sees of a <see cref="Counter"/> call: the context, the caller's scope, the instance.</summary>
public sealed record CounterCall(
    IDurableObjectContext<string, CounterState> Self,
    IServiceProvider Services,
    Guid InstanceId,
    CancellationToken Ct);

/// <summary>A counter, with a method that runs what the test passes, as a call of the object.</summary>
[DurableObject(Name)]
public sealed class Counter(IDurableObjectContext<string, CounterState> self, IServiceProvider services) {
    public const string Name = "tests.counter";

    private readonly Guid _instanceId = Guid.CreateVersion7();

    public ValueTask<Result<int>> AddAsync(int by, CancellationToken ct) {
        var count = (self.State?.Count ?? 0) + by;
        self.State = new CounterState(count, self.State?.Note);
        return ValueTask.FromResult(Result<int>.Success(count));
    }

    /// <summary>Keeps <paramref name="note"/> with the count: a state of the size the test chooses.</summary>
    public ValueTask<Result> NoteAsync(string note, CancellationToken ct) {
        self.State = new CounterState(self.State?.Count ?? 0, note);
        return ValueTask.FromResult(Result.Success());
    }

    public ValueTask<Result> RunAsync(Guid body, CancellationToken ct) {
        return CallBodies.Run(body, new CounterCall(self, services, _instanceId, ct));
    }

    [ReadsOnly]
    public ValueTask<Result<int>> CountAsync(CancellationToken ct) {
        return ValueTask.FromResult(Result<int>.Success(self.State?.Count ?? 0));
    }

    [ReadsOnly]
    public ValueTask<Result> PeekAsync(Guid body, CancellationToken ct) {
        return CallBodies.Run(body, new CounterCall(self, services, _instanceId, ct));
    }
}

/// <summary>The state of <see cref="Pairing"/>, as in the spec's example.</summary>
public sealed record Pending(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("wrongAttempts")] int WrongAttempts);

/// <summary>How a redemption ended.</summary>
public enum PairingOutcome {
    Paired,
    WrongCode,
    Expired
}

/// <summary>What a test's body sees of a <see cref="Pairing"/> call.</summary>
public sealed record PairingCall(IDurableObjectContext<Guid, Pending> Self, IServiceProvider Services, CancellationToken Ct);

/// <summary>One call of <see cref="Pairing.OnAlarmAsync"/>, as the object saw it.</summary>
public sealed record AlarmCall(Guid Key, string? Tenant, DateTimeOffset? AlarmAt, bool IsApplicationCall, Pending? State);

/// <summary>What the alarms of <see cref="Pairing"/> do: clear the object, unless the test says otherwise.</summary>
public sealed class AlarmProbe {
    public ConcurrentQueue<AlarmCall> Calls { get; } = new();

    public Func<PairingCall, ValueTask<Result>>? Behavior { get; set; }
}

/// <summary>The spec's pairing: a code that expires, with an alarm that clears it.</summary>
[DurableObject(Name)]
public sealed class Pairing(
    IDurableObjectContext<Guid, Pending> self,
    TimeProvider time,
    AlarmProbe probe,
    IServiceProvider services) : IDurableAlarm {
    public const string Name = "tests.pairing";

    public ValueTask<Result> StartAsync(string code, TimeSpan validFor, CancellationToken ct) {
        var expiresAt = time.GetUtcNow() + validFor;
        self.State = new Pending(code, expiresAt, 0);
        self.SetAlarm(expiresAt);
        return ValueTask.FromResult(Result.Success());
    }

    public ValueTask<Result<PairingOutcome>> RedeemAsync(string code, CancellationToken ct) {
        if (self.State is not { } pending || time.GetUtcNow() >= pending.ExpiresAt)
            return ValueTask.FromResult(Result<PairingOutcome>.Success(PairingOutcome.Expired));

        if (code != pending.Code) {
            if (pending.WrongAttempts >= 4) self.Clear();
            else self.State = pending with { WrongAttempts = pending.WrongAttempts + 1 };
            return ValueTask.FromResult(Result<PairingOutcome>.Success(PairingOutcome.WrongCode));
        }

        self.Clear();
        return ValueTask.FromResult(Result<PairingOutcome>.Success(PairingOutcome.Paired));
    }

    [ReadsOnly]
    public ValueTask<Result<DateTimeOffset?>> AlarmAtAsync(CancellationToken ct) {
        return ValueTask.FromResult(Result<DateTimeOffset?>.Success(self.AlarmAt));
    }

    public ValueTask<Result> RunAsync(Guid body, CancellationToken ct) {
        return CallBodies.Run(body, new PairingCall(self, services, ct));
    }

    public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
        probe.Calls.Enqueue(new AlarmCall(self.Key, (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantId,
            self.AlarmAt, ApplicationCall.IsActive, self.State));
        if (probe.Behavior is { } behavior) return behavior(new PairingCall(self, services, ct));

        self.Clear();
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>A state with a discriminator, which must stay the first member of the stored text.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Circle), "circle")]
[JsonDerivedType(typeof(Square), "square")]
public abstract record Shape;

public sealed record Circle([property: JsonPropertyName("radius")] double Radius) : Shape;

public sealed record Square([property: JsonPropertyName("side")] double Side) : Shape;

/// <summary>An object with an integral key and a polymorphic state.</summary>
[DurableObject(Name)]
public sealed class Drawing(IDurableObjectContext<long, Shape> self) {
    public const string Name = "tests.drawing";

    public ValueTask<Result> DrawAsync(Shape shape, CancellationToken ct) {
        self.State = shape;
        return ValueTask.FromResult(Result.Success());
    }

    [ReadsOnly]
    public ValueTask<Result<Shape?>> ShapeAsync(CancellationToken ct) {
        return ValueTask.FromResult(Result<Shape?>.Success(self.State));
    }
}
