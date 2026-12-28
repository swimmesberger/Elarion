using System.Runtime.CompilerServices;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary>
/// The messages the modules declare. Those of a layer, such as a job or the advance of a workflow, are contracts of that layer;
/// the queue holds their rows and reads them for it.
/// </summary>
internal sealed class QueueStoredContracts(IEnumerable<QueueHandlerDescriptor> consumers) : IStoredContracts {
    private const int PageSize = 500;

    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. consumers.Distinct().Where(static consumer => consumer.MessageType is not null).Select(static consumer => new StoredContract {
            Kind = StoredContractKinds.Messages, Name = consumer.Name, Aliases = consumer.Aliases, PayloadType = consumer.MessageType,
            IsHandled = !consumer.Outside
        })
    ];

    // Only columns the first version of the table has, so a new build can ask before its migrations ran.
    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        var catalog = services.GetRequiredService<QueueCatalog>();
        var layers = services.GetServices<IQueueHandlerSource>().Select(static source => source.MessageNames).OfType<StoredMessageNames>().ToArray();
        var declared = services.GetServices<IStoredContracts>().SelectMany(static other => other.Contracts)
            .SelectMany(static contract => contract.Aliases.Prepend(contract.Name).Select(name => (contract.Kind, name))).ToHashSet();
        await using var store = QueueStoreCall.Open(services);
        var names = await store.Session.QueryAsync<StoredNameCount>(
                $"""
                 SELECT name, count(CASE WHEN state <> {MessageStates.Dead} THEN 1 END) AS open, count(CASE WHEN state = {MessageStates.Dead} THEN 1 END) AS ended
                 FROM {store.Tables.M} GROUP BY name ORDER BY name
                 """, cancellationToken)
            .ConfigureAwait(false);
        var read = new List<string>();
        foreach (var name in names) {
            var consumer = catalog.Find(name.Name);
            if (consumer is not null && name.Open > 0) read.Add(name.Name);
            if (ContractOf(name.Name) is { } contract)
                yield return new StoredContractRows { Kind = contract.Kind, Name = contract.Name, Open = name.Open, Ended = name.Ended };
        }

        Guid? last = null;
        while (read.Count > 0) {
            var after = last is { } id ? new SqlStatement($" AND id > {id}") : SqlStatement.Empty;
            var page = await store.Session.QueryAsync<StoredBody>(
                    $"""
                     SELECT id, name, queue, body, due_on_utc, key, role FROM {store.Tables.M}
                     WHERE state <> {MessageStates.Dead} AND name IN {read}{after}
                     ORDER BY id LIMIT {PageSize}
                     """, cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in page) {
                if (await ErrorOfAsync(catalog.Find(row.Name)!, row, store.Services, cancellationToken).ConfigureAwait(false) is not { } error) continue;

                var contract = ContractOf(row.Name) ?? (StoredContractKinds.Messages, row.Name);
                yield return new StoredContractRows { Kind = contract.Kind, Name = contract.Name, Error = error, Row = row.Id.ToString() };
            }

            if (page.Count < PageSize) break;

            last = page[^1].Id;
        }

        // None for a message this build takes and nobody declares: the framework sends it to itself.
        (string Kind, string Name)? ContractOf(string message) {
            var contract = (StoredContractKinds.Messages, message);
            if (!declared.Contains(contract))
                foreach (var layer in layers)
                    if (message.StartsWith(layer.Prefix, StringComparison.Ordinal))
                        contract = (layer.Kind, message[layer.Prefix.Length..]);

            return declared.Contains(contract) || catalog.Find(message) is null ? contract : null;
        }
    }

    private static async Task<Exception?> ErrorOfAsync(QueueHandlerDescriptor consumer, StoredBody row, IServiceProvider services, CancellationToken ct) {
        try {
            if (consumer.OpenAsync is { } open) await open(services, [row.ToStored()], ct).ConfigureAwait(false);
            // Given out to a consumer outside of the application, which gets it as this build reads it.
            else consumer.Deserialize?.Invoke(row.Body, services.GetRequiredService<IElarionJsonSerialization>().Options);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            // As for a worker, whatever it throws means that it cannot be read.
            return ex;
        }
    }
}

/// <summary>The messages of one name, those that are dead apart.</summary>
[SqlRecord]
internal sealed partial record StoredNameCount {
    public required string Name { get; init; }
    public required long Open { get; init; }
    public required long Ended { get; init; }
}

/// <summary>What a consumer opens of a message.</summary>
[SqlRecord]
internal sealed partial record StoredBody {
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Queue { get; init; }
    public required string Body { get; init; }
    public required DateTimeOffset DueOnUtc { get; init; }
    public string? Key { get; init; }
    public string? Role { get; init; }

    public StoredMessage ToStored() {
        return new StoredMessage { Id = Id, Name = Name, Queue = Queue, Body = Body, DueAt = DueOnUtc, Key = Key, Role = Role };
    }
}
