using Elarion.Abstractions.Contracts;

namespace Elarion.Journals;

/// <summary>
/// The entries of the declared journals, and the names under which every consumer of a journal keeps its position, the
/// consumers of integration events included.
/// </summary>
internal sealed class JournalStoredContracts(JournalCatalog catalog) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.Journals.SelectMany(static journal => journal.Descriptor.Entries.Select(entry => new StoredContract {
            Kind = StoredContractKinds.Entries, Name = NameOf(journal.Descriptor.Name, entry.Name),
            Aliases = [.. entry.Aliases.Select(alias => NameOf(journal.Descriptor.Name, alias))], PayloadType = entry.Type, IsHandled = true
        })),
        .. catalog.Consumers.Select(static consumer => new StoredContract {
            Kind = StoredContractKinds.Consumers, Name = consumer.Name, Aliases = consumer.Aliases
        })
    ];

    /// <summary>The name of an entry's contract: two journals may each have an entry of the same name.</summary>
    public static string NameOf(string journal, string entry) {
        return $"{journal}/{entry}";
    }
}
