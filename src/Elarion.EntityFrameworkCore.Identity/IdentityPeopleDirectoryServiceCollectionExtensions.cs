using System.Linq.Expressions;
using Elarion.Abstractions.Identity;
using Elarion.EntityFrameworkCore.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Identity-backed <see cref="IPeopleDirectory"/>.</summary>
public static class IdentityPeopleDirectoryServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IdentityPeopleDirectory{TDbContext,TUser,TRole,TKey}"/> as the scoped
    /// <see cref="IPeopleDirectory"/> (ADR-0204): people are the Identity users, groups their roles. A directory the
    /// application registered itself is kept (<c>TryAdd</c>).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">
    /// A person's display name, as a query over the user entity; <see langword="null"/> names a person by its user name.
    /// </param>
    /// <typeparam name="TDbContext">The context that maps the Identity model.</typeparam>
    /// <typeparam name="TUser">The user entity.</typeparam>
    /// <typeparam name="TRole">The role entity.</typeparam>
    /// <typeparam name="TKey">The Identity key type.</typeparam>
    /// <example>
    /// <code>
    /// services.AddElarionIdentityPeopleDirectory&lt;AppDbContext, ApplicationUser, ApplicationRole, Guid&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionIdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>(
        this IServiceCollection services,
        Expression<Func<TUser, string?>>? name = null)
        where TDbContext : DbContext
        where TUser : IdentityUser<TKey>
        where TRole : IdentityRole<TKey>
        where TKey : IEquatable<TKey>, IParsable<TKey> {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IPeopleDirectory) && !descriptor.IsKeyedService))
            return services;

        services.AddSingleton(new IdentityPeopleDirectoryOptions<TUser> { Name = name ?? (user => user.UserName) });
        services.AddScoped<IPeopleDirectory, IdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>>();
        return services;
    }
}
