using Elarion.Abstractions.Messaging;

namespace Elarion.Messaging;

/// <summary>
/// An integration-event bus that ends each delivery in the transaction of its consumer. The consumers of a host with it need
/// no inbox, and the host starts without an idempotency store for them.
/// </summary>
public interface ITransactionalEventBus : IIntegrationEventBus;
