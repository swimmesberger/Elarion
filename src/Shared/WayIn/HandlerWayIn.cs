using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// Whether the handler a protocol serves a caller through is an operation, compiled into each protocol package that
/// dispatches to a handler the application declares (CalDAV and CardDAV sources, the Web Push endpoints). A caller
/// reaches such a handler from outside the application, so it must be a way in (spec 0086, FR-043): a handler without
/// <c>[Operation]</c> is refused by its guard on every request, and the protocol would answer each one as if the user
/// had nothing to see. The check reads the <see cref="HandlerMetadata"/> the generator registers for each handler, keyed
/// by its request type, and the attribute on the handler class that metadata names, which the generated registration
/// roots: no scan and nothing the trimmer removes.
/// </summary>
internal static class HandlerWayIn {
    /// <summary>
    /// The sentence that refuses the handler of <paramref name="requestType"/> because it is no operation, or
    /// <see langword="null"/> when it is one, or when no generated registration describes it (a handler registered by
    /// hand has no guard, so the protocol reaches it).
    /// </summary>
    /// <param name="services">The application's root provider.</param>
    /// <param name="requestType">The request type the protocol sends.</param>
    /// <param name="servedAs">What the protocol serves through it, such as <c>the calendar source 'shifts'</c>.</param>
    public static string? Refusal(IServiceProvider services, Type requestType, string servedAs) {
        if (services is not IKeyedServiceProvider keyed
            || keyed.GetKeyedService(typeof(HandlerMetadata), requestType) is not HandlerMetadata handler)
            return null;
        if (handler.GetAttribute<OperationAttribute>() is not null) return null;

        return $"The handler {handler.HandlerType.Name}, which {servedAs} runs, is no operation: a caller reaches it through "
               + "the protocol, and a handler without [Operation] is refused outside an application call. Declare it "
               + "[Operation(Transports = OperationTransports.None)], which makes it a way in reached by no transport of "
               + "its own, and give it the permission or the requirements its callers need.";
    }
}
