using Elarion.Abstractions.Messaging;

namespace Elarion.Jobs;

/// <summary>
/// Marks the integration-event bus that makes each delivery a job (spec 0104): the consumers of a host with it need no
/// inbox, since the transaction of a consumer also ends its delivery.
/// </summary>
internal interface IJobEventBus : IIntegrationEventBus;
