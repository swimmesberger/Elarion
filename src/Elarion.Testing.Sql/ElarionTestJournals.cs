using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Journals;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The journals of the host under test (spec 0113, FR-030): <see cref="EntriesAsync{T}"/> lists what was appended, and
/// <see cref="RunConsumersAsync"/> lets every consumer read it on the calling test. <see cref="ElarionTestFixture.Journals"/>,
/// or <see cref="TenantStoreTestFixture.JournalsIn"/> for one tenant's store.
/// </summary>
/// <remarks>
/// The host composes the package <c>Elarion.Journals</c>, and its own worker is off (<c>Elarion:Journals:RunWorker</c> and
/// <c>Elarion:Queues:RunWorker</c> set to <see langword="false"/>). Both calls see what committed;
/// <see cref="ElarionTestScope.Journals"/> lists what an open test scope appended.
/// </remarks>
/// <example>
/// <code>
/// await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;IHandler&lt;PlaceOrder, Result&lt;Guid&gt;&gt;&gt;()
///     .HandleAsync(new PlaceOrder(customer, 120m), ct).AsTask());
/// (await host.Journals.EntriesAsync&lt;OrderEntry&gt;()).Should().ContainSingle().Which.Entry.Should().BeOfType&lt;OrderPlaced&gt;();
///
/// var calls = await host.Journals.RunConsumersAsync();
/// calls.Should().OnlyContain(call =&gt; call.Error == null);
/// </code>
/// </example>
public sealed class ElarionTestJournals {
    /// <summary>How many calls <see cref="RunConsumersAsync"/> makes before it gives up, unless told otherwise.</summary>
    public const int DefaultMaxCalls = 1000;

    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestJournals(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>The committed entries of a journal that are kept, oldest first.</summary>
    /// <typeparam name="T">The type with <c>[Journal]</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no journals, or not this one.</exception>
    public async Task<IReadOnlyList<TestEntry<T>>> EntriesAsync<T>(CancellationToken cancellationToken = default) where T : class {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestEntry<T>.From(await support.ListAsync(scope.ServiceProvider, typeof(T), cancellationToken));
    }

    /// <summary>
    /// Runs every consumer on the calling test until none is behind, one call at a time, each through the worker's own scope,
    /// tenant, pipeline and move of the position. A handler's failure does not throw: the call has the
    /// <see cref="TestJournalCall.Error"/>, and the entry waits in the consumer's private queue, whose due entries run here
    /// too. Due is by the host's <see cref="TimeProvider"/>, so a test that moves that clock makes a retry due.
    /// </summary>
    /// <param name="maxCalls">How many calls it makes before it gives up on a consumer that appends to the journal it reads.</param>
    /// <param name="cancellationToken">Cancels the reads and the token of a running handler.</param>
    /// <returns>Every call, in order.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host composes no journals, or runs its own worker, or something is left after <paramref name="maxCalls"/>.
    /// </exception>
    public async Task<IReadOnlyList<TestJournalCall>> RunConsumersAsync(int maxCalls = DefaultMaxCalls, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCalls, 1);
        var services = _fixture.Services;
        var support = Support(services);
        // The calls commit: the next test scope starts from a reset.
        _fixture.MarkCommitted();
        IServiceScopeFactory scopes = _tenantId is null ? services.GetRequiredService<IServiceScopeFactory>() : new TenantScopes(services, _tenantId);
        return [
            .. (await support.RunAsync(scopes, maxCalls, cancellationToken)).Select(static call => new TestJournalCall {
                Consumer = call.Consumer, Ids = call.Ids, Request = call.Request, Attempt = call.Attempt, Error = call.Error,
                IsRetry = call.FromPrivateQueue
            })
        ];
    }

    internal static IJournalTestSupport Support(IServiceProvider services) {
        return services.GetService<IJournalTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test composes no journals, so it has no entries to list or read. Reference the package Elarion.Journals "
                   + "in the application (a host with a SQL database then registers it), or call AddElarionJournals in the host.");
    }
}

/// <summary>The entries a test scope sees on its own session (<see cref="ElarionTestScope.Journals"/>).</summary>
public sealed class ElarionTestScopeJournals {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeJournals(IServiceProvider services) {
        _services = services;
    }

    /// <summary>The entries of a journal as the scope's session sees them, oldest first.</summary>
    /// <typeparam name="T">The type with <c>[Journal]</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no journals, or not this one.</exception>
    public async Task<IReadOnlyList<TestEntry<T>>> EntriesAsync<T>(CancellationToken cancellationToken = default) where T : class {
        return TestEntry<T>.From(await ElarionTestJournals.Support(_services).ListAsync(_services, typeof(T), cancellationToken));
    }
}

/// <summary>An entry of a journal.</summary>
/// <typeparam name="T">The journal's type.</typeparam>
public sealed record TestEntry<T> where T : class {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The entry, read back from the store.</summary>
    public required T Entry { get; init; }

    /// <summary>Its key, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>Its number; <see langword="null"/> until a consumer looked for it.</summary>
    public long? Number { get; init; }

    /// <summary>When it was appended.</summary>
    public required DateTimeOffset AppendedAt { get; init; }

    internal static IReadOnlyList<TestEntry<T>> From(IReadOnlyList<JournalListing> listings) {
        return [
            .. listings.Select(static listing => new TestEntry<T> {
                Id = listing.Entry.Id, Entry = (T)listing.Value, Key = listing.Entry.Key, Number = listing.Entry.Number,
                AppendedAt = listing.Entry.AppendedAt
            })
        ];
    }
}

/// <summary>One call <see cref="ElarionTestJournals.RunConsumersAsync"/> made, and how it ended.</summary>
public sealed record TestJournalCall {
    /// <summary>The name of the consumer.</summary>
    public required string Consumer { get; init; }

    /// <summary>The ids its handler got them under (<see cref="Elarion.Abstractions.Queues.IMessageContext.Id"/>).</summary>
    public required IReadOnlyList<Guid> Ids { get; init; }

    /// <summary>
    /// What the handler got: the entry or a <see cref="Elarion.Abstractions.Queues.Batch{T}"/>; <see langword="null"/> when a
    /// stored entry could not be read.
    /// </summary>
    public object? Request { get; init; }

    /// <summary>The attempt, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>What the call failed with, or <see langword="null"/>.</summary>
    public AppError? Error { get; init; }

    /// <summary>Whether it failed before, or waited behind one of its key that did.</summary>
    public required bool IsRetry { get; init; }
}
