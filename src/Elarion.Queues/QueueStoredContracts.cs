using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Queues;

namespace Elarion.Queues;

/// <summary>
/// The messages the modules declare. What the framework sends itself through a source (a job, the alarm of a durable object, the
/// delivery of an event) belongs to the package that sends it.
/// </summary>
internal sealed class QueueStoredContracts(IEnumerable<QueueHandlerDescriptor> consumers) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. consumers.Distinct().Where(static consumer => consumer.MessageType is not null).Select(static consumer => new StoredContract {
            Kind = StoredContractKinds.Messages, Name = consumer.Name, Aliases = consumer.Aliases, PayloadType = consumer.MessageType,
            IsHandled = !consumer.Outside
        })
    ];
}
