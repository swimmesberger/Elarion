using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Actors;

namespace Elarion.Tests.ActorJournals;

/// <summary>Actors that consume a journal (spec 0125), registered as an application's module is.</summary>
[AppModule("ActorJournalTests")]
public static partial class ActorJournalTestsModule;

/// <summary>A turn of an actor: which one, its key, the number of the entry, and the node it ran on.</summary>
public sealed record ActorTurn(string Actor, Guid Key, int Number, string Node);

/// <summary>What the actors do: say what the test wants, and record the turns that succeeded.</summary>
/// <param name="node">The name of the node the actors run on.</param>
/// <param name="turns">The turns of every node of a test, in the order they ended.</param>
public sealed class ActorScript(string node, ConcurrentQueue<ActorTurn> turns) {
    /// <summary>What the turn fails with, or <see langword="null"/>.</summary>
    public Func<ActorTurn, AppError?> Behavior { get; set; } = static _ => null;

    public IReadOnlyList<ActorTurn> Turns => [.. turns];

    internal async Task<Result> RunAsync(string actor, Guid key, int number) {
        await Task.Yield();
        var turn = new ActorTurn(actor, key, number, node);
        if (Behavior(turn) is { } error) return error;

        turns.Enqueue(turn);
        return Result.Success();
    }
}

/// <summary>An event with a journal of its own.</summary>
[Journal("accounts", Key = nameof(Account))]
public abstract record AccountEvent(Guid Account, int Number) : IIntegrationEvent;

[JournalEntry("credited")]
public sealed record Credited(Guid Account, int Number) : AccountEvent(Account, Number);

[JournalEntry("debited")]
public sealed record Debited(Guid Account, int Number) : AccountEvent(Account, Number);

/// <summary>Runs on whatever node has the entry, and takes entries of one type.</summary>
[Actor]
public sealed class LocalAccountActor(IActorContext<Guid> context, ActorScript script) {
    [ConsumeJournal("account-local")]
    public async Task OnCredited(Credited entry, CancellationToken ct) {
        var result = await script.RunAsync("local", context.Key, entry.Number);
        if (!result.IsSuccess) throw new InvalidOperationException(result.Error.Message);
    }
}

/// <summary>Runs on the home node only, and answers a result.</summary>
[Actor(Placement = ActorPlacementMode.SingleHome)]
public sealed class HomedAccountActor(IActorContext<Guid> context, ActorScript script) {
    [ConsumeJournal("account-homed", MaxAttempts = 3)]
    public Task<Result> OnEntry(AccountEvent entry) {
        return script.RunAsync("homed", context.Key, entry.Number);
    }
}

/// <summary>Runs on the node that holds the shard of its key.</summary>
[Actor(Placement = ActorPlacementMode.VirtualShards)]
public sealed class ShardedAccountActor(IActorContext<Guid> context, ActorScript script) {
    [ConsumeJournal("account-sharded")]
    public async ValueTask<Result<int>> OnEntry(AccountEvent entry) {
        var result = await script.RunAsync("sharded", context.Key, entry.Number);
        return result.IsSuccess ? entry.Number : result.Error;
    }
}
