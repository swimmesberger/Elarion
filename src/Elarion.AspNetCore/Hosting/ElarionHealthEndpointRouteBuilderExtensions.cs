using Elarion.AspNetCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the host's health (ADR-0272).</summary>
public static class ElarionHealthEndpointRouteBuilderExtensions {
    /// <summary>
    /// Answers <c>GET /healthz</c> with whether the host can do its work: <c>200</c> and <c>Healthy</c> when its database
    /// answers and every health check the application registered with <c>AddHealthChecks()</c> passes, else <c>503</c> and
    /// <c>Unhealthy</c>. Everyone may ask, and the answer says nothing else; the reason is in the log. The application's
    /// command <c>health</c> asks this endpoint, for a container image without a shell.
    /// </summary>
    /// <remarks>
    /// It asks the database, so use it to decide whether the host gets requests, not whether it is started again: starting
    /// it again does not bring a database back. In a host that redirects HTTP to HTTPS, add <c>.ShortCircuit()</c>, so that
    /// whoever asks over HTTP gets the answer and not the redirect.
    /// </remarks>
    /// <example>
    /// <code>
    /// app.MapElarion();
    /// app.MapElarionHealth();
    /// </code>
    /// </example>
    /// <param name="endpoints">The application's route builder.</param>
    /// <returns>The conventions of the health endpoint.</returns>
    public static IEndpointConventionBuilder MapElarionHealth(this IEndpointRouteBuilder endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.ServiceProvider.GetService<HealthCheckService>() is null)
            throw new InvalidOperationException(
                "MapElarionHealth asks the health checks the composition registered: call builder.AddElarion() first.");

        return endpoints.MapHealthChecks(HealthCommand.Path).AllowAnonymous();
    }
}
