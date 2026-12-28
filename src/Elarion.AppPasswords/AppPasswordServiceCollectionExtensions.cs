using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers app passwords and service accounts (ADR-0111, ADR-0256).</summary>
public static class AppPasswordServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IAppPasswords"/> and <see cref="IServiceAccounts"/> (scoped) and binds
    /// <see cref="AppPasswordOptions"/> from
    /// <paramref name="configuration"/>, conventionally the <see cref="AppPasswordOptions.SectionName"/> section, then
    /// applies <paramref name="configure"/>; the options are validated when the host starts. Binding is source-generated,
    /// so it is trimming- and NativeAOT-safe. Safe to call repeatedly.
    /// </summary>
    /// <remarks>
    /// Registers no store: app passwords are durable credentials, so a silent in-memory default would lose them on
    /// restart. Add <c>AddElarionPostgreSqlAppPasswords()</c> (production, <c>Elarion.AppPasswords.PostgreSql</c>),
    /// <see cref="AddElarionInMemoryAppPasswordStore"/> (tests, development) or an <see cref="IAppPasswordStore"/> of
    /// your own. Resolving <see cref="IAppPasswords"/> without a store throws, and so does <see cref="IServiceAccounts"/>
    /// without an <see cref="IServiceAccountStore"/>, which the first two bring.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section holding the <see cref="AppPasswordOptions"/> keys, or <see langword="null"/>.</param>
    /// <param name="configure">Adjusts the options after binding.</param>
    /// <example>
    /// <code>
    /// // appsettings.json: { "AppPasswords": { "SecretPrefix": "myapp_", "MaxPerUser": 20 } }
    /// builder.Services.AddElarionAppPasswords(builder.Configuration.GetSection(AppPasswordOptions.SectionName));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionAppPasswords(
        this IServiceCollection services, IConfiguration? configuration = null,
        Action<AppPasswordOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var builder = services.AddOptions<AppPasswordOptions>();
        if (configuration is not null) builder.Configure(options => configuration.Bind(options));
        if (configure is not null) builder.Configure(configure);
        builder.ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AppPasswordOptions>, AppPasswordOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IAppPasswords>(provider => new AppPasswordService(
            provider.GetService<IAppPasswordStore>() ?? throw new InvalidOperationException(
                "No IAppPasswordStore is registered. Call AddElarionPostgreSqlAppPasswords() "
                + "(Elarion.AppPasswords.PostgreSql), AddElarionInMemoryAppPasswordStore() for tests, or "
                + "register an IAppPasswordStore of your own."),
            provider.GetRequiredService<IOptions<AppPasswordOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<IPermissionCatalog>(),
            provider.GetService<IOpenSignIns>()));
        services.TryAddScoped<IServiceAccounts>(provider => new ServiceAccountService(
            provider.GetService<IServiceAccountStore>() ?? throw new InvalidOperationException(
                "No IServiceAccountStore is registered. Call AddElarionPostgreSqlAppPasswords() "
                + "(Elarion.AppPasswords.PostgreSql), AddElarionInMemoryAppPasswordStore() for tests, or "
                + "register an IServiceAccountStore beside your own IAppPasswordStore."),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetService<IOpenSignIns>()));
        // What a revoked, expired or replaced app password opened ends, and so does what a disabled service account has open
        // (spec 0141).
        services.AddElarionSignInCheck<AppPasswordSignInCheck>();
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
