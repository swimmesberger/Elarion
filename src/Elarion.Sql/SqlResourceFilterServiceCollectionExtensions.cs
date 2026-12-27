using Elarion.Abstractions.Authorization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the point check of a resource filter on the SQL tier (ADR-0287).</summary>
public static class SqlResourceFilterServiceCollectionExtensions {
    /// <summary>
    /// Registers <typeparamref name="TFilter"/> as the point check of <c>[RequireResource(typeof(TRecord))]</c>. The
    /// generated module registration calls it for every
    /// <see cref="SqlResourceFilterAttribute{TRecord}">[SqlResourceFilter]</see> whose <c>Register</c> is not
    /// <see langword="false"/>; an application calls it only in a host without the generated bootstrapper.
    /// </summary>
    /// <remarks>
    /// The check runs on the scope's <see cref="ISqlSession"/>. A keyed <see cref="IResourceAuthorizer"/> the application
    /// registered for <typeparamref name="TRecord"/> stays.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <typeparam name="TRecord">The resource type, as <c>[RequireResource]</c> names it.</typeparam>
    /// <typeparam name="TFilter">Its filter.</typeparam>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSqlResourceFilter<TRecord, TFilter>(this IServiceCollection services)
        where TRecord : ISqlRecord<TRecord>
        where TFilter : ISqlResourceFilter<TRecord> {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddKeyedScoped<IResourceAuthorizer>(typeof(TRecord),
            static (provider, _) => new SqlFilterResourceAuthorizer<TRecord, TFilter>(
                provider.GetRequiredService<ISqlSession>()));
        return services;
    }
}
