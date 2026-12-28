namespace Elarion.Abstractions.Contracts;

/// <summary>
/// The contracts of one store: the names it keeps rows under, and the types their payloads are read as (ADR-0315). A row
/// outlives the build that wrote it, so a type or a name that changes can break it.
/// </summary>
/// <remarks>
/// The build describes what every registered store names in <c>stored-schema.json</c> and compares it with the released contracts.
/// The stores of Elarion's packages register themselves. An application with a store of its own that keeps a payload registers it
/// the same way, as a singleton. <see cref="Contracts"/> is read while the application is built, without a database.
/// </remarks>
/// <example>
/// <code>
/// internal sealed class DraftContracts : IStoredContracts {
///     public IReadOnlyList&lt;StoredContract&gt; Contracts { get; } = [
///         new() { Kind = "drafts", Name = "invoice", PayloadType = typeof(InvoiceDraft) }
///     ];
/// }
///
/// builder.Services.AddSingleton&lt;IStoredContracts, DraftContracts&gt;();
/// </code>
/// </example>
public interface IStoredContracts {
    /// <summary>Every name this build reads rows under. A name is declared once for each kind.</summary>
    IReadOnlyList<StoredContract> Contracts { get; }
}
