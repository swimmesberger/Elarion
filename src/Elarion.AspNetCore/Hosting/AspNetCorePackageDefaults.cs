using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.AspNetCore.AspNetCorePackageDefaults")]

namespace Elarion.AspNetCore;

/// <summary>
/// The default registration of <c>Elarion.AspNetCore</c> (ADR-0152): ASP.NET's JSON options aligned with Elarion's,
/// the public base URL with its Development request fallback, the operation wire when a composed module has an
/// operation on it, the host's health with its command, and the start check that refuses a web host that never mapped
/// its routes with <c>app.MapElarion()</c>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class AspNetCorePackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        services.AddElarionHttpJson();
        // Before the framework defaults, so core's configured-only IPublicBaseUrl defers to the one that adds the
        // Development request fallback (ADR-0205). Scoped like core's, so an application's replacement may be scoped.
        services.AddHttpContextAccessor();
        services.TryAddSingleton<HttpPublicBaseUrl>();
        services.TryAddScoped<IPublicBaseUrl>(static sp => sp.GetRequiredService<HttpPublicBaseUrl>());
        if (elarion.Uses(ElarionCapability.Rpc))
            services.AddElarionOperations();

        // The host's health (ADR-0272): the platform's health checks, with the database as one of them, for
        // app.MapElarionHealth() and the command that asks it.
        var health = services.AddHealthChecks();
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IDatabaseProbe)))
            health.Add(new HealthCheckRegistration(DatabaseHealthCheck.Name,
                static sp => new DatabaseHealthCheck(sp.GetRequiredService<IDatabaseProbe>()), null, null));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IElarionCommand>(HealthCommand.Instance));

        // Only a host that serves HTTP must map its routes; a worker that references the package for its types need not.
        elarion.CheckAtStart(static provider =>
            provider.GetService<IServer>() is not null && provider.GetService<ElarionEndpointMap>() is { IsMapped: false }
                ? "The host serves HTTP, and maps none of its operations: call app.MapElarion() after app.UseElarion()."
                : null);
        // Each declared HTTP API is the host's to map (ADR-0233): one left out would serve none of its routes.
        elarion.CheckAtStart(static provider =>
            provider.GetService<IServer>() is not null && provider.GetService<ElarionHttpApiMap>() is { Unmapped: [_, ..] unmapped }
                ? "The host serves HTTP, and maps no route of the HTTP API "
                  + string.Join(", ", unmapped.Select(static name => $"'{name}'"))
                  + ", which its handlers declare with [HttpApi]: call app.MapElarionHttpApi(\"" + unmapped[0]
                  + "\", \"/prefix\") for each, after app.UseElarion()."
                : null);
    }
}
