using Elarion.Abstractions;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// The way in of a handler a test registers by hand. The generator registers an operation twice, as its handler and as
/// its way in (spec 0088, ADR-0246); a handler registered by hand has no way in, so a transport, which resolves the way
/// in, cannot reach it. A test that stands a handler registered by hand in for an operation, to drive a transport, gives
/// it its way in here: the handler's own registration, wrapped as the generator wraps the pipeline it builds a second
/// time.
/// </summary>
/// <remarks>
/// The way in wraps the registration of the handler, so it runs the stages the test built and no others: a test that
/// asks the way in to check who may call builds its authorization stage with <c>checksCaller: true</c> and registers the
/// way in itself.
/// </remarks>
internal static class WayInByHand {
    /// <summary>Registers the way in of the handler of <typeparamref name="TRequest"/>, with the given lifetime.</summary>
    public static IServiceCollection AddWayIn<TRequest, TResponse>(this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Scoped) {
        services.Add(new ServiceDescriptor(typeof(IOperation<TRequest, TResponse>),
            static sp => new Operation<TRequest, TResponse>(sp.GetRequiredService<IHandler<TRequest, TResponse>>()),
            lifetime));
        return services;
    }

    /// <summary>Registers the way in of the stream handler of <typeparamref name="TRequest"/>.</summary>
    public static IServiceCollection AddStreamWayIn<TRequest, TItem>(this IServiceCollection services,
        ServiceLifetime lifetime = ServiceLifetime.Scoped) {
        services.Add(new ServiceDescriptor(typeof(IStreamOperation<TRequest, TItem>),
            static sp => new StreamOperation<TRequest, TItem>(sp.GetRequiredService<IStreamHandler<TRequest, TItem>>()),
            lifetime));
        return services;
    }

    /// <summary>
    /// Registers the way in of every handler and stream handler registered so far that has none, with the lifetime of
    /// its handler: for a test host that registers several handlers by hand and reaches them through a transport. Call
    /// it after the last handler is registered.
    /// </summary>
    public static IServiceCollection AddWayInsOfHandlersRegisteredByHand(this IServiceCollection services) {
        foreach (var descriptor in services.ToList()) {
            if (descriptor.IsKeyedService || !descriptor.ServiceType.IsConstructedGenericType) continue;
            var definition = descriptor.ServiceType.GetGenericTypeDefinition();
            var (wayIn, adapter) = definition == typeof(IHandler<,>)
                ? (typeof(IOperation<,>), typeof(Operation<,>))
                : definition == typeof(IStreamHandler<,>)
                    ? (typeof(IStreamOperation<,>), typeof(StreamOperation<,>))
                    : (null, null);
            if (wayIn is null || adapter is null) continue;

            var arguments = descriptor.ServiceType.GetGenericArguments();
            var wayInType = wayIn.MakeGenericType(arguments);
            if (services.Any(existing => !existing.IsKeyedService && existing.ServiceType == wayInType)) continue;

            var adapterType = adapter.MakeGenericType(arguments);
            var handlerType = descriptor.ServiceType;
            services.Add(new ServiceDescriptor(wayInType,
                sp => Activator.CreateInstance(adapterType, sp.GetRequiredService(handlerType))!,
                descriptor.Lifetime));
        }

        return services;
    }
}
