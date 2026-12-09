using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the generator of EF Core create scripts for the database commands (ADR-0188).</summary>
public static class EntityFrameworkCreateScriptsServiceCollectionExtensions {
    /// <summary>
    /// Registers the generator <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c> writes an EF Core
    /// context's create script with. <c>builder.AddElarion(…)</c> calls it for every host that references this package;
    /// a host that composes without it calls it itself. Safe to call twice.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddEntityFrameworkCreateScripts(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelScriptGenerator>(DbContextCreateScriptGenerator.Instance));
        return services;
    }
}
