using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Workflows;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The queues of the host under test (spec 0126, FR-029): <see cref="MessagesAsync{T}"/> lists what waits or is dead, and
/// <see cref="RunDueAsync"/> runs what is due on the calling test. <see cref="ElarionTestFixture.Queues"/>, or
/// <see cref="TenantStoreTestFixture.QueuesIn"/> for one tenant's store.
/// </summary>
/// <remarks>
/// The host composes the package <c>Elarion.Queues</c>, and its own worker is off (<c>Elarion:Queues:RunWorker</c> set to
/// <see langword="false"/>). Both calls see what committed; <see cref="ElarionTestScope.Queues"/> lists what an open test
/// scope sent.
/// </remarks>
/// <example>
/// <code>
/// await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;IQueue&lt;MakeThumbnail&gt;&gt;()
///     .EnqueueAsync(new MakeThumbnail(id, 320), ct).AsTask());
/// (await host.Queues.MessagesAsync&lt;MakeThumbnail&gt;()).Should().ContainSingle();
///
/// var calls = await host.Queues.RunDueAsync();
/// calls.Should().OnlyContain(call =&gt; call.Error == null);
/// </code>
/// </example>
public sealed class ElarionTestQueues {
    /// <summary>How many calls <see cref="RunDueAsync"/> makes before it gives up, unless told otherwise.</summary>
    public const int DefaultMaxCalls = 1000;

    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestQueues(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>
    /// The committed messages of <typeparamref name="T"/> that wait, run or are dead, oldest first. One that is done is gone.
    /// </summary>
    /// <typeparam name="T">A type with <c>[Queue]</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no queues, or no handler of the type.</exception>
    public async Task<IReadOnlyList<TestMessage<T>>> MessagesAsync<T>(CancellationToken cancellationToken = default) where T : class {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestMessage<T>.From(await support.ListAsync(scope.ServiceProvider, typeof(T), cancellationToken));
    }

    /// <summary>
    /// Runs the due messages of every queue on the calling test until none is due, one call at a time: the queue of the
    /// highest priority first, and between those of one priority the message due first. Each call goes through the worker's own
    /// claim, scope, tenant, pipeline and end. A handler's failure does not throw: the call has the
    /// <see cref="TestQueueCall.Error"/>, and its messages wait for a retry or are dead by the rules of the queue. Due is by the
    /// host's <see cref="TimeProvider"/>, so a test that moves that clock makes a delayed message or a retry due.
    /// </summary>
    /// <param name="maxCalls">How many calls it makes before it gives up on a message that keeps sending itself.</param>
    /// <param name="cancellationToken">Cancels the claims and the token of a running handler.</param>
    /// <returns>Every call, in order.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host composes no queues, or runs its own worker, or something is still due after <paramref name="maxCalls"/>; or a
    /// workflow's method asked for steps that differ from its run's record, which the message names.
    /// </exception>
    public async Task<IReadOnlyList<TestQueueCall>> RunDueAsync(int maxCalls = DefaultMaxCalls, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCalls, 1);
        var services = _fixture.Services;
        var support = Support(services);
        // The calls commit: the next test scope starts from a reset.
        _fixture.MarkCommitted();
        IServiceScopeFactory scopes = _tenantId is null ? services.GetRequiredService<IServiceScopeFactory>() : new TenantScopes(services, _tenantId);
        var calls = await support.RunDueAsync(scopes, maxCalls, cancellationToken);
        // Spec 0083, FR-041: a workflow's method that does not replay its record fails the test, not only its run.
        if (calls.FirstOrDefault(static call => call.Error?.Code == WorkflowErrors.ReplayDiffers) is { Error: { } differs })
            throw new InvalidOperationException(differs.Message);

        return [
            .. calls.Select(static call => new TestQueueCall {
                Name = call.Name, Queue = call.Queue, Ids = call.Ids, Request = call.Request, Attempt = call.Attempt, Error = call.Error
            })
        ];
    }

    internal static IQueueTestSupport Support(IServiceProvider services) {
        return services.GetService<IQueueTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test composes no queues, so it has no messages to list or run. Reference the package Elarion.Queues in "
                   + "the application (a host with a SQL database then registers it), or call AddElarionQueues in the host.");
    }
}

/// <summary>The messages a test scope sees on its own session (<see cref="ElarionTestScope.Queues"/>).</summary>
public sealed class ElarionTestScopeQueues {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeQueues(IServiceProvider services) {
        _services = services;
    }

    /// <summary>The messages of <typeparamref name="T"/> as the scope's session sees them, oldest first.</summary>
    /// <typeparam name="T">A type with <c>[Queue]</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no queues, or no handler of the type.</exception>
    public async Task<IReadOnlyList<TestMessage<T>>> MessagesAsync<T>(CancellationToken cancellationToken = default) where T : class {
        return TestMessage<T>.From(await ElarionTestQueues.Support(_services).ListAsync(_services, typeof(T), cancellationToken));
    }
}

/// <summary>A message of a queue that did not end, or is dead.</summary>
/// <typeparam name="T">The message's type.</typeparam>
public sealed record TestMessage<T> where T : class {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The message, read back from the store.</summary>
    public required T Message { get; init; }

    /// <summary>Where it stands.</summary>
    public required MessageState State { get; init; }

    /// <summary>The time before which it does not start.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>The attempts it had.</summary>
    public required int Attempts { get; init; }

    /// <summary>What its last attempt failed with, or <see langword="null"/>.</summary>
    public AppError? Error { get; init; }

    internal static IReadOnlyList<TestMessage<T>> From(IReadOnlyList<QueueListing> listings) {
        return [
            .. listings.Select(static listing => new TestMessage<T> {
                Id = listing.Info.Id, Message = (T)listing.Message, State = listing.Info.State, DueAt = listing.Info.DueAt,
                Attempts = listing.Info.Attempts, Error = listing.Info.Error
            })
        ];
    }
}

/// <summary>One call <see cref="ElarionTestQueues.RunDueAsync"/> made, and how it ended.</summary>
public sealed record TestQueueCall {
    /// <summary>The name of its messages.</summary>
    public required string Name { get; init; }

    /// <summary>The queue they waited in, which is the name unless several names share one.</summary>
    public required string Queue { get; init; }

    /// <summary>The ids of its messages.</summary>
    public required IReadOnlyList<Guid> Ids { get; init; }

    /// <summary>
    /// What the handler got: the message, a <see cref="Batch{T}"/> or a <see cref="DeadMessage{T}"/>; <see langword="null"/>
    /// when the stored message could not be read.
    /// </summary>
    public object? Request { get; init; }

    /// <summary>The attempt, starting at 1; the highest of a batch.</summary>
    public required int Attempt { get; init; }

    /// <summary>What the call failed with, or <see langword="null"/>.</summary>
    public AppError? Error { get; init; }
}
