using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Tests.DurableObjects;

// The test objects of spec 0074, with the interface, the handle and the descriptor written by hand in the shape the
// generator emits (pull request 2 generates them): the handle passes each call to IDurableObjectCalls with a static
// lambda that calls the method on the instance the runtime created.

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

    private readonly Guid _instanceId = Guid.NewGuid();

    public ValueTask<Result<int>> AddAsync(int by, CancellationToken ct) {
        var count = (self.State?.Count ?? 0) + by;
        self.State = new CounterState(count, self.State?.Note);
        return ValueTask.FromResult(Result<int>.Success(count));
    }

    public ValueTask<Result> RunAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct) {
        return body(new CounterCall(self, services, _instanceId, ct));
    }

    [ReadsOnly]
    public ValueTask<Result<int>> CountAsync(CancellationToken ct) {
        return ValueTask.FromResult(Result<int>.Success(self.State?.Count ?? 0));
    }

    [ReadsOnly]
    public ValueTask<Result> PeekAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct) {
        return body(new CounterCall(self, services, _instanceId, ct));
    }
}

/// <summary>The interface the generator writes for <see cref="Counter"/>.</summary>
public interface ICounter {
    ValueTask<Result<int>> AddAsync(int by, CancellationToken ct);

    ValueTask<Result> RunAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct);

    ValueTask<Result<int>> CountAsync(CancellationToken ct);

    ValueTask<Result> PeekAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct);
}

/// <summary>The handle and descriptor the generator writes for <see cref="Counter"/>.</summary>
internal sealed class CounterHandle(IDurableObjectCalls calls, string key) : ICounter {
    private static readonly DurableObjectMethod Add = new("AddAsync");
    private static readonly DurableObjectMethod Run = new("RunAsync");
    private static readonly DurableObjectMethod Count = new("CountAsync") { ReadsOnly = true };
    private static readonly DurableObjectMethod Peek = new("PeekAsync") { ReadsOnly = true };

    public static readonly DurableObjectDescriptor<string, CounterState> Descriptor = new() {
        Name = Counter.Name,
        Module = "DurableObjectTests",
        ObjectType = typeof(Counter),
        InterfaceType = typeof(ICounter),
        HasAlarm = false,
        Methods = [Add, Run, Count, Peek],
        Create = static (services, context) => new Counter(context, services),
        StateJson = static options => (JsonTypeInfo<CounterState>)options.GetTypeInfo(typeof(CounterState)),
        CreateHandle = static (calls, key) => new CounterHandle(calls, key)
    };

    public ValueTask<Result<int>> AddAsync(int by, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Add, key, by, static (instance, by, ct) => ((Counter)instance).AddAsync(by, ct), ct);
    }

    public ValueTask<Result> RunAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Run, key, body,
            static (instance, body, ct) => ((Counter)instance).RunAsync(body, ct), ct);
    }

    public ValueTask<Result<int>> CountAsync(CancellationToken ct) {
        return calls.CallAsync(Descriptor, Count, key, default(ValueTuple),
            static (instance, _, ct) => ((Counter)instance).CountAsync(ct), ct);
    }

    public ValueTask<Result> PeekAsync(Func<CounterCall, ValueTask<Result>> body, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Peek, key, body,
            static (instance, body, ct) => ((Counter)instance).PeekAsync(body, ct), ct);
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

    public ValueTask<Result> RunAsync(Func<PairingCall, ValueTask<Result>> body, CancellationToken ct) {
        return body(new PairingCall(self, services, ct));
    }

    public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
        probe.Calls.Enqueue(new AlarmCall(self.Key, (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantId,
            self.AlarmAt, ApplicationCall.IsActive, self.State));
        if (probe.Behavior is { } behavior) return behavior(new PairingCall(self, services, ct));

        self.Clear();
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>The interface the generator writes for <see cref="Pairing"/>.</summary>
public interface IPairing {
    ValueTask<Result> StartAsync(string code, TimeSpan validFor, CancellationToken ct);

    ValueTask<Result<PairingOutcome>> RedeemAsync(string code, CancellationToken ct);

    ValueTask<Result<DateTimeOffset?>> AlarmAtAsync(CancellationToken ct);

    ValueTask<Result> RunAsync(Func<PairingCall, ValueTask<Result>> body, CancellationToken ct);
}

/// <summary>The handle and descriptor the generator writes for <see cref="Pairing"/>.</summary>
internal sealed class PairingHandle(IDurableObjectCalls calls, Guid key) : IPairing {
    private static readonly DurableObjectMethod Start = new("StartAsync");
    private static readonly DurableObjectMethod Redeem = new("RedeemAsync");
    private static readonly DurableObjectMethod AlarmAt = new("AlarmAtAsync") { ReadsOnly = true };
    private static readonly DurableObjectMethod Run = new("RunAsync");

    public static readonly DurableObjectDescriptor<Guid, Pending> Descriptor = new() {
        Name = Pairing.Name,
        Module = "DurableObjectTests",
        ObjectType = typeof(Pairing),
        InterfaceType = typeof(IPairing),
        HasAlarm = true,
        Methods = [Start, Redeem, AlarmAt, Run],
        Create = static (services, context) => new Pairing(context, services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<AlarmProbe>(), services),
        StateJson = static options => (JsonTypeInfo<Pending>)options.GetTypeInfo(typeof(Pending)),
        CreateHandle = static (calls, key) => new PairingHandle(calls, key)
    };

    public ValueTask<Result> StartAsync(string code, TimeSpan validFor, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Start, key, (code, validFor),
            static (instance, args, ct) => ((Pairing)instance).StartAsync(args.code, args.validFor, ct), ct);
    }

    public ValueTask<Result<PairingOutcome>> RedeemAsync(string code, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Redeem, key, code,
            static (instance, code, ct) => ((Pairing)instance).RedeemAsync(code, ct), ct);
    }

    public ValueTask<Result<DateTimeOffset?>> AlarmAtAsync(CancellationToken ct) {
        return calls.CallAsync(Descriptor, AlarmAt, key, default(ValueTuple),
            static (instance, _, ct) => ((Pairing)instance).AlarmAtAsync(ct), ct);
    }

    public ValueTask<Result> RunAsync(Func<PairingCall, ValueTask<Result>> body, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Run, key, body,
            static (instance, body, ct) => ((Pairing)instance).RunAsync(body, ct), ct);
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

/// <summary>The interface the generator writes for <see cref="Drawing"/>.</summary>
public interface IDrawing {
    ValueTask<Result> DrawAsync(Shape shape, CancellationToken ct);

    ValueTask<Result<Shape?>> ShapeAsync(CancellationToken ct);
}

/// <summary>The handle and descriptor the generator writes for <see cref="Drawing"/>.</summary>
internal sealed class DrawingHandle(IDurableObjectCalls calls, long key) : IDrawing {
    private static readonly DurableObjectMethod Draw = new("DrawAsync");
    private static readonly DurableObjectMethod ShapeOf = new("ShapeAsync") { ReadsOnly = true };

    public static readonly DurableObjectDescriptor<long, Shape> Descriptor = new() {
        Name = Drawing.Name,
        Module = "DurableObjectTests",
        ObjectType = typeof(Drawing),
        InterfaceType = typeof(IDrawing),
        Methods = [Draw, ShapeOf],
        Create = static (_, context) => new Drawing(context),
        StateJson = static options => (JsonTypeInfo<Shape>)options.GetTypeInfo(typeof(Shape)),
        CreateHandle = static (calls, key) => new DrawingHandle(calls, key)
    };

    public ValueTask<Result> DrawAsync(Shape shape, CancellationToken ct) {
        return calls.CallAsync(Descriptor, Draw, key, shape,
            static (instance, shape, ct) => ((Drawing)instance).DrawAsync(shape, ct), ct);
    }

    public ValueTask<Result<Shape?>> ShapeAsync(CancellationToken ct) {
        return calls.CallAsync(Descriptor, ShapeOf, key, default(ValueTuple),
            static (instance, _, ct) => ((Drawing)instance).ShapeAsync(ct), ct);
    }
}

[JsonSerializable(typeof(CounterState))]
[JsonSerializable(typeof(Pending))]
[JsonSerializable(typeof(Shape))]
internal sealed partial class DurableObjectTestsJson : JsonSerializerContext;

/// <summary>A scoped service, to tell the caller's scope from another.</summary>
public sealed class ScopeMarker {
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>The test objects registered the way the generator registers them, on the job store's test host.</summary>
internal static class DurableObjectTestRegistration {
    /// <summary>
    /// The runtime, the three test objects, their JSON, the probe of the alarms and a scoped marker. <paramref name="drain"/>
    /// leaves out the host's own job worker, so the test support's drain runs the alarms with the test's clock.
    /// </summary>
    public static void Add(IServiceCollection services, bool drain = true) {
        services.AddElarionDurableObjects();
        if (drain) services.RemoveAll<JobWorker>();
        services.AddSingleton<DurableObjectDescriptor>(CounterHandle.Descriptor);
        services.AddSingleton<DurableObjectDescriptor>(PairingHandle.Descriptor);
        services.AddSingleton<DurableObjectDescriptor>(DrawingHandle.Descriptor);
        services.ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(DurableObjectTestsJson.Default));
        services.TryAddSingleton<AlarmProbe>();
        services.TryAddScoped<ScopeMarker>();
        services.TryAddScoped<AfterCommitWork>();
        services.TryAddScoped<StoreScopeWriter>();
    }
}
