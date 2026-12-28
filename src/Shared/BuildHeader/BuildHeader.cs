using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// Names the server's build in an answer (<see cref="BuildIdentity.HttpHeader"/>, spec 0162), so that an open page hears of a
/// deployment with its next call; compiled into each package whose answers name it. The endpoint has the build as metadata;
/// <c>UseElarion()</c> writes the header before authorization and rate limiting, whose refusals never reach the endpoint, and
/// the endpoint writes it for a host without that middleware.
/// </summary>
internal static class BuildHeader {
    /// <summary>The build the endpoints of a host name: the one it registered, or that of its composed code.</summary>
    internal static BuildIdentity Of(IServiceProvider services) {
        return services.GetService<BuildIdentity>() ?? BuildIdentity.Of(services);
    }

    /// <summary>Writes the header when the request's endpoint names its build.</summary>
    internal static void Write(HttpContext context) {
        if (context.GetEndpoint()?.Metadata.GetMetadata<BuildIdentity>() is { } build)
            context.Response.Headers[BuildIdentity.HttpHeader] = build.Value;
    }

    /// <summary>Writes the header when the answer starts: the host's exception handler clears the ones written before.</summary>
    internal static void WriteAtStart(HttpContext context) {
        if (context.GetEndpoint()?.Metadata.GetMetadata<BuildIdentity>() is not { } build) return;

        context.Response.OnStarting(static state => {
            var (response, value) = ((HttpResponse, string))state;
            response.Headers[BuildIdentity.HttpHeader] = value;
            return Task.CompletedTask;
        }, (context.Response, build.Value));
    }
}
