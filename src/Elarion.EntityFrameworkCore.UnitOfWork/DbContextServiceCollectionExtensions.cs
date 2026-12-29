using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers an EF Core context on the scoped SQL session, which is the unit of work of the request scope
/// (ADR-0142): the context is created on the session's connection and enlists in the session's transaction, so a
/// handler on the context, a handler on the session and the framework stores commit and roll back together, and
/// several contexts share one database and one transaction.
/// </summary>
public static class DbContextServiceCollectionExtensions {
    /// <summary>
    /// Registers <typeparamref name="TContext"/> as a scoped context on the scope's SQL session.
    /// <paramref name="configure"/> chooses the EF Core provider over the session's connection
    /// (<c>(options, connection) =&gt; options.UseNpgsql(connection)</c>); the database itself is the one the host
    /// registered for the session (<c>AddElarionPostgreSql</c>, <c>AddElarionSqlite</c>,
    /// <c>AddElarionSqlDatabase</c>), and resolving the context without one fails with a message that says so. The
    /// context chooses its own provider: the host's (<see cref="AddElarionDbContextProvider"/>) is not applied to it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The context joins every transaction the session opens, whenever it is resolved. Before the session commits, it
    /// saves the context's tracked changes, so a handler that forgot <c>SaveChangesAsync</c> still commits its writes
    /// atomically with the transaction. Each commit, rollback and savepoint of the session reaches the context's own
    /// transaction interceptors as if the context had performed it, so an interceptor of the application's own keeps
    /// working.
    /// </para>
    /// <para>
    /// The transaction belongs to the session: beginning one on the context (<c>Database.BeginTransactionAsync</c>,
    /// <c>EnsureCreated</c>, <c>Migrate</c>) throws. Begin a unit of work with <see cref="IUnitOfWork.BeginAsync"/>, and
    /// change the schema with the migration plan.
    /// </para>
    /// <para>
    /// Also registers the classifier that answers EF Core's <see cref="DbUpdateConcurrencyException"/> as a stale row
    /// (<c>concurrency.conflict</c>, ADR-0138). Call it once per context type; the options it builds are scoped, so
    /// do not register the context with <c>AddDbContextPool</c> as well.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionPostgreSql(builder.Configuration.GetConnectionString("app")!);
    /// builder.Services.AddElarionDbContext&lt;AppDbContext&gt;((options, connection) =&gt; options.UseNpgsql(connection));
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionDbContext<
        [DynamicallyAccessedMembers(ContextMembers)] TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder, DbConnection> configure)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        return Register<TContext>(services, (_, options, connection) => configure(options, connection));
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> as a scoped context on the scope's SQL session, created with the EF Core
    /// provider the host named (<c>UseDbContextProvider</c>, <see cref="AddElarionDbContextProvider"/>) over the
    /// session's connection and then with <paramref name="configure"/>. This is how a packaged module registers its
    /// context: the module names no provider and composes on whichever database the host names (ADR-0203).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The context enlists in the session as the overload with a provider delegate describes. <paramref name="configure"/>
    /// is for options that do not depend on the database, such as a naming convention: a module's names are those of
    /// its own migrations, so the host's provider brings no naming convention to them.
    /// </para>
    /// <para>
    /// SQLite has no schemas: on SQLite, every table and view the model places in a schema gets the name
    /// <c>{schema}_{name}</c>, the name a module's SQLite scripts give it (ADR-0143). On PostgreSQL the model's schemas
    /// stay as declared. Resolving the context when the host named no provider throws; a host composed through
    /// <c>AddElarion</c> refuses to start instead, naming the context.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // In a module's ConfigureServices:
    /// services.AddElarionDbContext&lt;TimeTrackingDbContext&gt;(options =&gt; options.UseSnakeCaseNamingConvention());
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionDbContext<
        [DynamicallyAccessedMembers(ContextMembers)] TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder>? configure = null)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        Register<TContext>(services, (sp, options, connection) => {
            var provider = sp.GetService<HostDbContextProvider>()
                           ?? throw new InvalidOperationException(
                               $"{typeof(TContext).Name} takes its EF Core provider from the host, and none is named: " +
                               "call AddElarionDbContextProvider((options, connection) => options.UseNpgsql(connection)), " +
                               "or UseDbContextProvider in AddElarion.");
            provider.Configure(options, connection);
            configure?.Invoke(options);
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(HostProviderOptionsExtension.Instance);
        });
        services.AddSingleton(new HostProvidedDbContext(typeof(TContext)));
        return services;
    }

    /// <summary>
    /// Names the EF Core provider of every context registered without one (<c>AddElarionDbContext&lt;T&gt;()</c>), for
    /// example <c>(options, connection) =&gt; options.UseNpgsql(connection)</c>: the delegate chooses the provider over
    /// the session's connection, with the provider options every such context shares. A host names it once; in the
    /// composition entry, call <c>UseDbContextProvider</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The provider is named already.</exception>
    public static IServiceCollection AddElarionDbContextProvider(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder, DbConnection> configure) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(HostDbContextProvider)))
            throw new InvalidOperationException(
                "The host names its EF Core provider twice; name it once, with UseDbContextProvider in AddElarion.");

        services.AddSingleton(new HostDbContextProvider(configure));
        return services;
    }

    private static IServiceCollection Register<
        [DynamicallyAccessedMembers(ContextMembers)] TContext>(
        IServiceCollection services,
        Action<IServiceProvider, DbContextOptionsBuilder, DbConnection> configure)
        where TContext : DbContext {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(TContext)))
            throw new InvalidOperationException(
                $"{typeof(TContext).Name} is registered already. Register a context once, with AddElarionDbContext " +
                "and not also with AddDbContext, so it is created on the SQL session.");

        services.TryAddScoped<SessionTransactionReplay>();

        // The context first: AddDbContext adds its own registration of the context with TryAdd and keeps this one.
        services.AddScoped(static sp => {
            var enlistment = Enlistment(sp);
            var context = ActivatorUtilities.CreateInstance<TContext>(sp);
            enlistment.Enlist(new DbContextSessionParticipant(context, sp.GetRequiredService<SessionTransactionReplay>()));
            return context;
        });

        services.AddDbContext<TContext>((sp, options) => {
            var enlistment = Enlistment(sp);
            configure(sp, options, enlistment.Connection);
            options.AddInterceptors(sp.GetRequiredService<SessionTransactionReplay>());
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(SessionOptionsExtension.Instance);
            // A host that enforces tenant rows (ADR-0190): the session prepares the context's commands as it prepares its
            // own statements, with the tenant's setting. Outside a session transaction nothing else sets the tenant for a
            // context's command.
            if (sp.GetService<SqlTenantRowsSetting>() is not null)
                options.AddInterceptors(
                    new SessionStatementCommandInterceptor(enlistment), new SessionStatementSavepointInterceptor(enlistment),
                    new SessionStatementConnectionInterceptor(enlistment));
        });

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConcurrencyFailureClassifier, StaleRowConcurrencyFailureClassifier>());

        return services;
    }

    internal const DynamicallyAccessedMemberTypes ContextMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.NonPublicConstructors
        | DynamicallyAccessedMemberTypes.PublicProperties;

    private static ISqlSessionEnlistment Enlistment(IServiceProvider services) {
        return services.GetService<ISqlSessionEnlistment>()
               ?? throw new InvalidOperationException(
                   "An Elarion DbContext is created on the scope's SQL session, and no session is registered. " +
                   "Register the database first: AddElarionPostgreSql (Elarion.Sql.PostgreSql), AddElarionSqlite " +
                   "(Elarion.Sql.Sqlite) or AddElarionSqlDatabase (Elarion.Sql).");
    }
}
