using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the EF Core halves of the database commands: the generator of create scripts (ADR-0188) and the describer of
/// a context's model for the drift check of <c>db status</c> and <c>db snapshot</c> (ADR-0192).
/// </summary>
public static class EntityFrameworkCreateScriptsServiceCollectionExtensions {
    /// <summary>
    /// Registers the generator <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c> writes an EF Core
    /// context's create script with, and the describer <c>db status</c> and <c>db snapshot</c> compare every registered
    /// context's model with the schema snapshot through. <c>builder.AddElarion(…)</c> calls it for every host that
    /// references this package; a host that composes without it calls it itself. Safe to call twice.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddEntityFrameworkCreateScripts(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelScriptGenerator>(DbContextCreateScriptGenerator.Instance));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelSchemaDescriber>(DbContextSchemaDescriber.Instance));
        return services;
    }
}
