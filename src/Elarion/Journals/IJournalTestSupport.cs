using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Journals;

/// <summary>
/// What the package <c>Elarion.Testing.Sql</c> asks the journals for (spec 0113, FR-030), so it references no journal. Not
/// for an application, whose tests use <c>ElarionTestFixture.Journals</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJournalTestSupport {
    /// <summary>
    /// The kept entries of the journal <paramref name="journalType"/>, oldest first, as the SQL session of
    /// <paramref name="services"/> sees them: also those its open transaction appended, which have no number.
    /// </summary>
    Task<IReadOnlyList<JournalListing>> ListAsync(IServiceProvider services, Type journalType, CancellationToken ct);

    /// <summary>The same for a layer's journal, whose entries only the layer can read back.</summary>
    Task<IReadOnlyList<StoredEntry>> ListAsync(IServiceProvider services, string journal, CancellationToken ct);

    /// <summary>
    /// Runs the consumers of a store, and what is due in their private queues, one call at a time until none has an entry
    /// left that it may take now by the host's clock.
    /// </summary>
    /// <param name="scopes">The store's scopes: the application's, or one tenant's under a store per tenant.</param>
    /// <param name="maxCalls">How many calls it makes before it gives up on a consumer that keeps appending to its own journal.</param>
    /// <param name="ct">Cancels the reads and the calls' tokens.</param>
    /// <param name="only">The names of the consumers it runs, or <see langword="null"/> for every one.</param>
    /// <exception cref="InvalidOperationException">
    /// The host runs its own worker, which would race the call; or something is left after <paramref name="maxCalls"/>.
    /// </exception>
    Task<IReadOnlyList<JournalCallReport>> RunAsync(IServiceScopeFactory scopes, int maxCalls, CancellationToken ct,
        IReadOnlyCollection<string>? only = null);

    /// <summary>A test emptied the tables: what the host remembers of them does not hold any more.</summary>
    void Forget();
}

/// <summary>An entry as <see cref="IJournalTestSupport.ListAsync(IServiceProvider, Type, CancellationToken)"/> lists it.</summary>
/// <param name="Entry">The entry; its number is <see langword="null"/> until a consumer looked for it.</param>
/// <param name="Value">The entry, read back as a consumer would.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record JournalListing(StoredEntry Entry, object Value);

/// <summary>One call of a consumer.</summary>
/// <param name="Consumer">Its name.</param>
/// <param name="Ids">The ids its handler got the entries under.</param>
/// <param name="Request">What the handler got; <see langword="null"/> when the stored entries could not be read.</param>
/// <param name="Attempt">The attempt, starting at 1.</param>
/// <param name="Error">What the call failed with, or <see langword="null"/>.</param>
/// <param name="FromPrivateQueue">Whether the entry failed before and came from the consumer's private queue.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record JournalCallReport(
    string Consumer, IReadOnlyList<Guid> Ids, object? Request, int Attempt, AppError? Error, bool FromPrivateQueue);
