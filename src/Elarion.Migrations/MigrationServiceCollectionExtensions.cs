using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Shared registration for migration providers (ADR-0060).</summary>
public static class MigrationServiceCollectionExtensions {
    /// <summary>
    /// Registers the database-neutral migration runner over the <see cref="IMigrationDatabaseFactory"/> the
    /// provider registered (for example through <c>AddElarionPostgreSql</c>): the host configures the provider
    /// once and calls this with the step sources and neutral options. The plan merges the embedded scripts of
    /// <see cref="MigrationOptions.AddScripts"/>, every registered <see cref="ICodeMigration"/> (see
    /// <see cref="AddCodeMigration{T}"/> and <c>[GenerateContractSetRegistration(typeof(ICodeMigration))]</c>), every
    /// registered <see cref="IRequiredData"/> (see <see cref="AddRequiredData{T}"/>),
    /// every <see cref="IMigrationStepSource"/> added through the options or registered as a service (EF Core
    /// migrations), into one version-ordered sequence per migration stream: the streams added through the options or
    /// registered as a service (<see cref="AddElarionMigrationStream"/>; the generated bootstrapper registers one per
    /// module that declares its schema) and the application's (ADR-0143). Applies pending migrations before the host
    /// reports ready unless <see cref="MigrationOptions.ApplyOnStartup"/> is disabled. On a host that keeps a store per
    /// tenant (an <see cref="ITenantStoreMigrator"/> is registered) the configured database is the catalog: the runner
    /// runs the catalog's steps there and then the tenant's on every tenant store (ADR-0160). Also registers the
    /// <see cref="MigrationRunnerFactory"/>, and the database commands (<c>db migrate</c>, <c>db status</c>, …) on the
    /// application's command line, which the host runs with <c>builder.RunElarionCommandAsync(args)</c> (ADR-0150).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Configures the neutral <see cref="MigrationOptions"/>: script sources via
    /// <see cref="MigrationOptions.AddScripts"/>, further step sources via
    /// <see cref="MigrationOptions.AddStepSource"/>. May be omitted when every step comes from registered code
    /// migrations.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSql(connectionString);   // provider choice for every subsystem
    /// builder.Services.AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, "MyApp.Migrations."));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionMigrations(
        this IServiceCollection services, Action<MigrationOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new MigrationOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(provider => new MigrationRunnerFactory(options, provider));
        // The database commands (ADR-0150) on the application's command line (builder.RunElarionCommandAsync).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IElarionCommand>(MigrationCommands.Instance));
        // contracts check, which every host with a database gets (ADR-0315).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IElarionCommand>(ContractCommands.Instance));
        return services.AddElarionMigrationRunner(options, provider => {
            var logger = provider.GetService<ILogger<MigrationRunner>>();
            var factory = provider.GetRequiredService<MigrationRunnerFactory>();
            var database = provider.GetRequiredService<IMigrationDatabaseFactory>().Create(options, logger);

            // A store per tenant (ADR-0160): the configured database is the catalog, and the tenant's steps run on every
            // tenant store after the catalog's.
            if (provider.GetService<ITenantStoreMigrator>() is { } tenants)
                return new CatalogFirstMigrationRunner(
                    (MigrationRunner)factory.Create(database, MigrationStore.Catalog), tenants,
                    () => factory.Create(database).DescribePlan());

            return factory.Create(database);
        });
    }

    /// <summary>
    /// Registers a migration stream (ADR-0143) that every runner the host builds through
    /// <see cref="AddElarionMigrations"/> includes. The generated bootstrapper calls this in <c>AddElarion</c> for each
    /// module that declares its schema (<c>[AppModule(…, Schema = …)]</c>), whether or not configuration switches the
    /// module off: a switched-off module's steps still run and its tables stay.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="stream">The stream.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionMigrationStream(this IServiceCollection services, MigrationStream stream) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(stream);
        services.AddSingleton(stream);
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="T"/> as a code step of the migration plan (ADR-0081): a singleton
    /// <see cref="ICodeMigration"/>. The compile-time alternative for a whole assembly is a
    /// <c>[GenerateContractSetRegistration(typeof(ICodeMigration))]</c> method (ADR-0070). Safe to call twice.
    /// </summary>
    /// <typeparam name="T">The code migration; stateless, with a parameterless or DI-constructible constructor.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddCodeMigration<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        this IServiceCollection services)
        where T : class, ICodeMigration {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICodeMigration, T>());
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="T"/> as required data (ADR-0154): a repeatable step of the migration plan that
    /// runs after the versioned steps and again whenever its <see cref="IRequiredData.Revision"/> changes. A singleton
    /// <see cref="IRequiredData"/>; the compile-time alternative for a whole assembly is a
    /// <c>[GenerateContractSetRegistration(typeof(IRequiredData))]</c> method. Safe to call twice.
    /// </summary>
    /// <typeparam name="T">The required data; stateless, with a parameterless or DI-constructible constructor.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddRequiredData<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        this IServiceCollection services)
        where T : class, IRequiredData {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequiredData, T>());
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="T"/> as seed data (ADR-0154): development and demo rows that <c>db seed</c> loads
    /// and the migration plan never runs. A singleton <see cref="ISeedData"/>; seeds run in registration order. Safe to
    /// call twice.
    /// </summary>
    /// <typeparam name="T">The seed; stateless, with a parameterless or DI-constructible constructor.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddSeedData<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        this IServiceCollection services)
        where T : class, ISeedData {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISeedData, T>());
        return services;
    }

    /// <summary>
    /// Registers <paramref name="runnerFactory"/> as the single <see cref="IMigrationRunner"/> plus —
    /// unless <see cref="MigrationOptions.ApplyOnStartup"/> is disabled — a hosted service that applies
    /// pending migrations before the host reports ready and fails startup on error. A provider's
    /// <c>AddElarion…Migrations</c> validates its options and connection, then calls this. Fails loud on a
    /// second registration: the runner migrates exactly one database.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The migration options.</param>
    /// <param name="runnerFactory">Builds the provider's <see cref="IMigrationRunner"/> from the service provider.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionMigrationRunner(
        this IServiceCollection services,
        MigrationOptions options,
        Func<IServiceProvider, IMigrationRunner> runnerFactory) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(runnerFactory);

        // Fail loud on a second registration: silently keeping the first would leave the second
        // database unmigrated. One runner per host; a second database is a second host concern.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IMigrationRunner)))
            throw new InvalidOperationException(
                "An Elarion migration runner was already registered on this service collection; the runner migrates exactly one database.");

        services.AddSingleton<IMigrationRunner>(runnerFactory);

        if (options.ApplyOnStartup)
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MigrationHostedService>());

        return services;
    }
}
