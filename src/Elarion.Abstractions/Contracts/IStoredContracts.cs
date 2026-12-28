namespace Elarion.Abstractions.Contracts;

/// <summary>
/// What a store of the composed host keeps and a later build has to read (ADR-0315). Registered as an enumerable singleton,
/// one for each store. The build writes them into <c>stored-schema.json</c> and compares that with the last release, and
/// <c>contracts check</c> asks the database. An application with a store of its own takes part in the same way.
/// </summary>
/// <example>
/// <code>
/// internal sealed class DraftContracts : IStoredContracts {
///     public IReadOnlyList&lt;StoredContract&gt; Contracts { get; } =
///         [new() { Kind = "drafts", Name = "invoice", PayloadType = typeof(InvoiceDraft) }];
/// }
///
/// services.AddSingleton&lt;IStoredContracts, DraftContracts&gt;();
/// </code>
/// </example>
public interface IStoredContracts {
    /// <summary>The contracts, read once the host is built. No name may be twice in a kind.</summary>
    IReadOnlyList<StoredContract> Contracts { get; }

    /// <summary>
    /// Reads what the database holds of them, for <c>contracts check</c>: how many rows each stored name has, also a name this
    /// build does not know, and each row that cannot be read. <see langword="null"/>, the default, when the store cannot be
    /// asked; the command then says so.
    /// </summary>
    /// <remarks>It writes nothing. Several answers for one name are added up.</remarks>
    /// <param name="services">A scope of the store that is asked: in a tenant where each tenant has a store.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    IAsyncEnumerable<StoredContractRows>? CheckAsync(IServiceProvider services, CancellationToken cancellationToken) {
        return null;
    }
}
