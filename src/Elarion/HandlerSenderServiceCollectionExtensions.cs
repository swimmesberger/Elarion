using Elarion;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the typed in-process <see cref="IHandlerSender"/>.</summary>
public static class HandlerSenderServiceCollectionExtensions {
    /// <summary>
    /// Registers the typed in-process <see cref="IHandlerSender"/> (scoped) so a handler can dispatch a request
    /// to another handler <b>by type</b>, within the caller's scope/transaction — the mediator-style send and the
    /// replacement for the removed <c>IDomainEventBus.RequestAsync</c> (see ADR-0010).
    /// </summary>
    public static IServiceCollection AddElarionHandlerSender(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IHandlerSender, HandlerSender>();
        return services;
    }
}
