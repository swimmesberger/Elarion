using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.DependencyInjection;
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
    public async Task Take(int value, string? tenant, [FromServices] IQueue<ReadingTaken> readings, CancellationToken ct,
        [FromServices] ITenantContext? tenants = null) {
        _last = value;

        using var entered = tenant is null ? null : tenants!.Scope(tenant);
        await readings.EnqueueAsync(new ReadingTaken(context.Key, value), ct);
    }

    /// <summary>Adds the value to the total that all nodes share, in a scope the method creates.</summary>
    public async Task<Result<int>> AddToTotal(int value, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<IMachineTotal>(context.Key).AddAsync(value, ct);
    }

    /// <summary>Adds the value to the total of one tenant.</summary>
    public async Task<Result<int>> AddToTotalOf(string tenant, int value, [FromServices] ITenantContext tenants,
        [FromServices] IDurableObjects objects, CancellationToken ct) {
        using var entered = tenants.Scope(tenant);
        return await objects.Get<IMachineTotal>(context.Key).AddAsync(value, ct);
    }
}

/// <summary>A scoped service that knows whether its scope has ended.</summary>
public sealed class CallScope : IAsyncDisposable {
    public bool HasEnded { get; private set; }

    public ValueTask DisposeAsync() {
        HasEnded = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>A service the tests do not register.</summary>
public sealed class NotRegistered;

/// <summary>An actor that answers with the services of its calls.</summary>
[Actor]
[Reentrant]
public sealed class CallScopesActor {
    private int _calls;

    public Task<CallScope[]> Both([FromServices] CallScope first, [FromServices] CallScope second) {
        return Task.FromResult(new[] { first, second });
    }

    /// <summary>Waits, and says whether the scope of the call was still there afterwards.</summary>
    public async Task<(CallScope Scope, bool HadEnded)> WaitFor(Task until, [FromServices] CallScope scope) {
        await until;
        return (scope, scope.HasEnded);
    }

    public async Task Fail(List<CallScope> seen, [FromServices] CallScope scope) {
        seen.Add(scope);
        await Task.Yield();
        throw new InvalidOperationException("the call failed");
    }

    public Task<int> Need([FromServices] NotRegistered service) {
        return Task.FromResult(service.GetHashCode());
    }

    public Task<int> Count() {
        return Task.FromResult(++_calls);
    }
}
