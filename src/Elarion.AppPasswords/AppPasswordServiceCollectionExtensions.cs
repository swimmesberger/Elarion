using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Elarion.AppPasswords.Operations;
using Elarion.ConfigurationSections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers app passwords and service accounts (ADR-0111, ADR-0256).</summary>
public static class AppPasswordServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IAppPasswords"/> and <see cref="IServiceAccounts"/> (scoped). The options are validated when the host
    /// starts. Safe to call repeatedly.
    /// </summary>
    /// <remarks>
    /// Registers no store: app passwords are durable credentials, so a silent in-memory default would lose them on
    /// restart. Add <c>AddElarionPostgreSqlAppPasswords()</c> (production),
    /// <see cref="AddElarionInMemoryAppPasswordStore"/> (tests, development) or an <see cref="IAppPasswordStore"/> of
    /// your own. Resolving <see cref="IAppPasswords"/> without a store throws, and so does <see cref="IServiceAccounts"/>
    /// without an <see cref="IServiceAccountStore"/>, which the first two bring.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <see cref="AppPasswordOptions.SectionName"/> of the host's configuration wins over them.
    /// </param>
    /// <example>
    /// <code>
    /// // appsettings.json: { "AppPasswords": { "MaxPerUser": 20 } }
    /// builder.Services.AddElarionAppPasswords(options => options.SecretPrefix = "myapp_");
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionAppPasswords(this IServiceCollection services, Action<AppPasswordOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        // Bound by the configuration-binding source generator, so it is trimming- and NativeAOT-safe.
        SectionOptions.Add<AppPasswordOptions>(services, AppPasswordOptions.SectionName, static (options, section) => section.Bind(options), configure);
        services.AddOptions<AppPasswordOptions>().ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AppPasswordOptions>, AppPasswordOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IAppPasswords>(provider => new AppPasswordService(
            provider.GetService<IAppPasswordStore>() ?? throw new InvalidOperationException(
                "No IAppPasswordStore is registered. Call AddElarionPostgreSqlAppPasswords() "
                + "on a host with PostgreSQL, AddElarionInMemoryAppPasswordStore() for tests, or "
                + "register an IAppPasswordStore of your own."),
            provider.GetRequiredService<IOptions<AppPasswordOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<IPermissionCatalog>(),
            provider.GetService<IOpenSignIns>()));
        services.TryAddScoped<IServiceAccounts>(provider => new ServiceAccountService(
            provider.GetService<IServiceAccountStore>() ?? throw new InvalidOperationException(
                "No IServiceAccountStore is registered. Call AddElarionPostgreSqlAppPasswords() "
                + "on a host with PostgreSQL, AddElarionInMemoryAppPasswordStore() for tests, or "
                + "register an IServiceAccountStore beside your own IAppPasswordStore."),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<IOpenSignIns>()));
        services.AddElarionServiceAccountPrincipals();
        // For the operations of the opt-in module alone, which a host with authorization names; hence the factory.
        services.TryAddScoped(static provider => new ServiceAccountRights(
            provider.GetRequiredService<IPermissionCatalog>(), provider.GetRequiredService<IPermissionGrants>(),
            provider.GetRequiredService<IPermissionChecker>(), provider.GetRequiredService<ICurrentUser>()));
        services.TryAddScoped(static provider => new ServiceAccountOperator(
            provider.GetRequiredService<IServiceAccounts>(), provider.GetRequiredService<IAppPasswords>(),
            provider.GetRequiredService<ServiceAccountRights>(), provider.GetRequiredService<IAuditScope>()));
        // What a revoked, expired or replaced app password opened ends, and so does what a disabled service account has open
        // (spec 0141).
        services.AddElarionSignInCheck<AppPasswordSignInCheck>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IServiceAccountPrincipals"/> (scoped), which needs no store. <see cref="AddElarionAppPasswords"/>
    /// and the authentication schemes call it, so a host that checks credentials of its own has it too. Safe to call repeatedly.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddElarionServiceAccountPrincipals(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<IServiceAccountPrincipals, ServiceAccountPrincipals>();
        return services;
    }

    /// <summary>
    /// Registers the <see cref="InMemoryAppPasswordStore"/> for app passwords and service accounts, replacing any other
    /// store: tests and single-node development only, because both vanish on restart.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddElarionInMemoryAppPasswordStore(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.RemoveAll<IAppPasswordStore>();
        services.RemoveAll<IServiceAccountStore>();
        // One instance behind both seams: a service account and its app passwords are one state.
        services.TryAddSingleton<InMemoryAppPasswordStore>();
        services.AddSingleton<IAppPasswordStore>(static provider => provider.GetRequiredService<InMemoryAppPasswordStore>());
        services.AddSingleton<IServiceAccountStore>(static provider => provider.GetRequiredService<InMemoryAppPasswordStore>());
        return services;
    }
}
