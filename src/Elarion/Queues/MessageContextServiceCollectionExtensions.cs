using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for <see cref="IMessageContext"/> (ADR-0275).</summary>
public static class MessageContextServiceCollectionExtensions {
    /// <summary>
    /// Registers the scoped <see cref="IMessageContext"/>. Once it is registered, the generated pipeline of a handler a
    /// queue can call attaches the stage that ends its messages in the handler's transaction.
    /// </summary>
    public static IServiceCollection AddElarionMessageContext(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<MessageRun>();
        services.TryAddScoped<IMessageContext>(static sp => sp.GetRequiredService<MessageRun>());
        return services;
    }
}
