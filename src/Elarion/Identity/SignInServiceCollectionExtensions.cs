using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Identity;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers what ends open connections and streams with their sign-in (spec 0141, ADR-0290).</summary>
public static class SignInServiceCollectionExtensions {
    /// <summary>
    /// Registers <typeparamref name="TCheck"/>, which says which sign-ins no longer hold, for an application with accounts of
    /// its own. Any number can be registered, and one that names a principal is enough. Registering the same type again
    /// changes nothing. Elarion's own checks, for devices, app passwords, service accounts and ASP.NET Core Identity, come with
    /// their packages.
    /// </summary>
    /// <typeparam name="TCheck">The check, created in a scope of its own each time it is asked.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionSignInCheck&lt;AccountCheck&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionSignInCheck<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCheck>(
        this IServiceCollection services) where TCheck : class, ISignInCheck {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionSignIns();
        services.TryAddScoped<TCheck>();
        if (services.All(static descriptor => descriptor.IsKeyedService
                || (descriptor.ImplementationInstance as SignInCheckDescriptor)?.Type != typeof(TCheck)))
            services.AddSingleton(new SignInCheckDescriptor(typeof(TCheck),
                static scope => scope.GetRequiredService<TCheck>()));
        return services;
    }

    /// <summary>
    /// Registers <see cref="ISignIns"/> and <see cref="IOpenSignIns"/>. The generated <c>AddElarion</c> and
    /// <see cref="AddElarionSignInCheck{TCheck}"/> call it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSignIns(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionNodeHints();
        services.TryAddSingleton<OpenSignIns>();
        services.TryAddSingleton<IOpenSignIns>(static provider => provider.GetRequiredService<OpenSignIns>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OpenSignIns>(
            static provider => provider.GetRequiredService<OpenSignIns>()));
        services.TryAddScoped<ISignIns>(static provider => new SignIns(provider.GetRequiredService<IOpenSignIns>(),
            provider.GetService<AfterCommitWork>(), provider.GetService<IUnitOfWork>()));
        return services;
    }
}
