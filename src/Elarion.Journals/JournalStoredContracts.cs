using System.Runtime.CompilerServices;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Journals;

/// <summary>
/// The entries of the declared journals, and the names under which every consumer of a journal keeps its position, the
/// consumers of integration events included.
/// </summary>
internal sealed class JournalStoredContracts(JournalCatalog catalog) : IStoredContracts {
    private const int PageSize = 500;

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

    /// <inheritdoc />
    /// <remarks>
    /// An entry every consumer of this build has passed is history. The integration events without a journal of their own share one
    /// whose descriptor names no entry: which of them are contracts another <see cref="IStoredContracts"/> says. One it does not name
    /// has no consumer in this build. That is common, and it is also how an event looks that was renamed without its former name, so
    /// one that a consumer has not passed yet is told and stops nothing.
    /// </remarks>
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        await using var store = JournalStoreCall.Open(services);
        var tables = store.Tables;
        var positions = await store.Session.QueryAsync<StoredPosition>(
                $"""
                 SELECT c.name, c.journal, j.last_number + (SELECT count(*) FROM {tables.I} i WHERE i.journal = c.journal) AS last_number,
                        coalesce((SELECT min(s.position) FROM {tables.S} s WHERE s.consumer = c.name), j.last_number) AS position
                 FROM {tables.C} c JOIN {tables.J} j ON j.name = c.journal
                 WHERE c.renamed_to IS NULL ORDER BY c.name
                 """, cancellationToken)
            .ConfigureAwait(false);
        foreach (var consumer in positions) {
            var waiting = Math.Max(0, consumer.LastNumber - consumer.Position);
            // The position itself is a row that has the name.
            yield return new StoredContractRows {
                Kind = StoredContractKinds.Consumers, Name = consumer.Name, Open = waiting, Ended = waiting == 0 ? 1 : 0
            };
        }

        var known = catalog.Consumers.SelectMany(static consumer => consumer.Aliases.Prepend(consumer.Name)).ToHashSet(StringComparer.Ordinal);
        var types = services.GetServices<IStoredContracts>().SelectMany(static other => other.Contracts)
            .Where(static contract => contract is { Kind: StoredContractKinds.Entries, PayloadType: not null })
            .SelectMany(static contract => contract.Aliases.Prepend(contract.Name).Select(name => (name, contract.PayloadType)))
            .ToDictionary(static entry => entry.name, static entry => entry.PayloadType!, StringComparer.Ordinal);
        var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
        foreach (var journal in catalog.Journals) {
            var name = journal.Descriptor.Name;
            // Without a consumer nothing waits.
            var passed = positions.Where(consumer => consumer.Journal == name && known.Contains(consumer.Name))
                .Select(static consumer => consumer.Position).DefaultIfEmpty(long.MaxValue).Min();
            var counts = await store.Session.QueryAsync<StoredNameCount>(
                    $"""
                     SELECT name, count(CASE WHEN number > {passed} THEN 1 END) AS open, count(CASE WHEN number <= {passed} THEN 1 END) AS ended
                     FROM {tables.E} WHERE part IN (SELECT part FROM {tables.P} WHERE journal = {name}) GROUP BY name ORDER BY name
                     """, cancellationToken)
                .ConfigureAwait(false);
            foreach (var count in counts)
                if (IsContract(count.Name)) yield return Rows(count.Name) with { Open = count.Open, Ended = count.Ended };
                else if (count.Open > 0) yield return Rows(count.Name) with { Ended = count.Open };

            for (long? last = passed; last < long.MaxValue;) {
                var page = await store.Session.QueryAsync<StoredEntryBody>(
                        $"""
                         SELECT number, name, body FROM {tables.E}
                         WHERE part IN (SELECT part FROM {tables.P} WHERE journal = {name}) AND number > {last.Value}
                         ORDER BY number LIMIT {PageSize}
                         """, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var entry in page)
                    if (ErrorOf(entry) is { } error) yield return Rows(entry.Name) with { Error = error, Row = $"number {entry.Number}" };

                if (page.Count < PageSize) break;

                last = page[^1].Number;
            }

            // What was appended and has no number yet; a row leaves the table once it has one.
            for (long? last = passed == long.MaxValue ? null : -1; last is not null;) {
                var page = await store.Session.QueryAsync<StoredEntryBody>(
                        $"SELECT seq AS number, name, body FROM {tables.I} WHERE journal = {name} AND seq > {last.Value} ORDER BY seq LIMIT {PageSize}",
                        cancellationToken)
                    .ConfigureAwait(false);
                foreach (var entry in page) {
                    yield return IsContract(entry.Name) ? Rows(entry.Name) with { Open = 1 } : Rows(entry.Name) with { Ended = 1 };
                    if (ErrorOf(entry) is { } error) yield return Rows(entry.Name) with { Error = error, Row = $"appended {entry.Number}" };
                }

                last = page.Count < PageSize ? null : page[^1].Number;
            }

            StoredContractRows Rows(string entry) => new() { Kind = StoredContractKinds.Entries, Name = NameOf(name, entry) };

            bool IsContract(string entry) => journal.Descriptor.Entries.Count > 0 || types.ContainsKey(NameOf(name, entry));

            Exception? ErrorOf(StoredEntryBody entry) {
                return types.TryGetValue(NameOf(name, entry.Name), out var type) ? UnreadablePayloadException.Check(entry.Body, type, json) : null;
            }
        }
    }
}

/// <summary>How far a consumer is, by its rearmost slice, and how far its journal goes.</summary>
[SqlRecord]
internal sealed partial record StoredPosition {
    public required string Name { get; init; }
    public required string Journal { get; init; }
    public required long LastNumber { get; init; }
    public required long Position { get; init; }
}

/// <summary>The entries of one name, those every consumer passed apart.</summary>
[SqlRecord]
internal sealed partial record StoredNameCount {
    public required string Name { get; init; }
    public required long Open { get; init; }
    public required long Ended { get; init; }
}

/// <summary>An entry as the check of what is stored reads it.</summary>
[SqlRecord]
internal sealed partial record StoredEntryBody {
    public required long Number { get; init; }
    public required string Name { get; init; }
    public required string Body { get; init; }
}
