using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Actors;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Actors.Blocks;

// An actor that works with the durable blocks as an application's does. The build writes its facade and the code that
// creates it, so the tests see what the generator makes of its constructor.

/// <summary>The module of the actor the tests of ADR-0323 call.</summary>
[AppModule("ActorTests")]
public static partial class ActorTestsModule;

/// <summary>What the actor sends for each value it takes.</summary>
[Queue("tests.actor-readings")]
public sealed record ReadingTaken(string Machine, int Value);

/// <summary>A queue needs a consumer; the tests look at the waiting messages and run none.</summary>
public sealed class ReadingTakenConsumer : IHandler<ReadingTaken> {
    public ValueTask<Result> HandleAsync(ReadingTaken reading, CancellationToken ct) {
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>The state of <see cref="MachineTotal"/>.</summary>
public sealed record MachineTotalState([property: JsonPropertyName("total")] int Total);

/// <summary>The sum of what the actors of all nodes reported for a machine.</summary>
[DurableObject("tests.machine-total")]
public sealed class MachineTotal(IDurableObjectContext<string, MachineTotalState> self) {
    public ValueTask<Result<int>> AddAsync(int value, CancellationToken ct) {
        var total = (self.State?.Total ?? 0) + value;
        self.State = new MachineTotalState(total);
        return ValueTask.FromResult(Result<int>.Success(total));
    }
}

/// <summary>An actor that keeps the last value in memory, and what must last in a queue and in a durable object.</summary>
[Actor]
public sealed class MachineActor(
    IActorContext<string> context,
    IServiceScopeFactory scopes,
    [FromKeyedServices("line")] IRoleLease line,
    [FromKeyedServices("night-shift")] IRoleLease? nightShift = null) {
    private int? _last;

    public Task<int?> Last() {
        return Task.FromResult(_last);
    }

    /// <summary>The roles of the leases the actor got.</summary>
    public Task<string[]> Roles() {
        return Task.FromResult(new[] { line.Role, nightShift?.Role ?? "none" });
    }

    /// <summary>Keeps the value and sends it, inside <paramref name="tenant"/> when there is one.</summary>
    public async Task Take(int value, string? tenant, CancellationToken ct) {
        _last = value;

        await using var scope = scopes.CreateAsyncScope();
        using var entered = tenant is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
        await scope.ServiceProvider.GetRequiredService<IQueue<ReadingTaken>>().EnqueueAsync(new ReadingTaken(context.Key, value), ct);
    }

    /// <summary>Adds the value to the total that all nodes share.</summary>
    public async Task<Result<int>> AddToTotal(int value, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<IMachineTotal>(context.Key).AddAsync(value, ct);
    }
}
