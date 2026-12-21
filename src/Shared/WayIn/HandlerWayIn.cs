using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// Whether the handler a transport serves a caller through has a way in, compiled into each package that dispatches to
/// a handler the application declares (the routes by name of the dispatcher, CalDAV and CardDAV sources, the Web Push
/// endpoints). A caller reaches such a handler from outside the application, so the transport resolves its way in,
/// <see cref="IOperation{TRequest,TResponse}"/> (ADR-0246), which only a handler with <c>[Operation]</c> has: without
/// one the transport could serve no request (spec 0088, FR-013). The check asks the container whether the way in is registered, for a
/// service type closed where the protocol's generic arguments are known, so no type is closed at run time; the name of
/// the handler is read off the <see cref="HandlerMetadata"/> the generator registers for each handler, keyed by its
/// request type.
/// </summary>
internal static class HandlerWayIn {
    /// <summary>
    /// The sentence that refuses the handler of <paramref name="requestType"/> because it has no way in, or
    /// <see langword="null"/> when <paramref name="wayIn"/> is registered. A handler registered by hand has no way in
    /// either.
    /// </summary>
    /// <param name="services">The application's root provider.</param>
    /// <param name="requestType">The request type the transport sends.</param>
    /// <param name="wayIn">The way in the transport resolves, <see cref="IOperation{TRequest,TResponse}"/> closed.</param>
    /// <param name="servedAs">What the transport serves through it, such as <c>the calendar source 'shifts'</c>.</param>
    public static string? Refusal(IServiceProvider services, Type requestType, Type wayIn, string servedAs) {
        if (services.GetService<IServiceProviderIsService>() is not { } probe || probe.IsService(wayIn)) return null;

        var handler = services is IKeyedServiceProvider keyed
                      && keyed.GetKeyedService(typeof(HandlerMetadata), requestType) is HandlerMetadata metadata
            ? $"The handler {metadata.HandlerType.Name}"
            : $"The handler of {requestType.Name}";
        return $"{handler}, which {servedAs} runs, is no operation: a caller reaches it there, a transport calls an "
               + "operation through its way in, and a handler without [Operation] has none. Declare it "
               + "[Operation(Transports = OperationTransports.None)], which makes it a way in reached by no transport of "
               + "its own, and give it the permission or the requirements its callers need.";
    }
}
