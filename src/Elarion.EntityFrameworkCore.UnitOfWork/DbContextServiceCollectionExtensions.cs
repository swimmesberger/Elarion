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
    /// <c>AddElarionSqlDatabase</c>), and resolving the context without one fails with a message that says so.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The context joins every transaction the session opens, whenever it is resolved. Before the session commits, it
    /// saves the context's tracked changes, so a handler that forgot <c>SaveChangesAsync</c> still commits its writes
    /// atomically with the transaction. Each commit, rollback and savepoint of the session reaches the context's own
    /// transaction interceptors as if the context had performed it, so the features that observe them (the in-memory
    /// integration events, settings change notifications, the audit trail) keep working.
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
            configure(options, enlistment.Connection);
            options.AddInterceptors(sp.GetRequiredService<SessionTransactionReplay>());
            // A host that enforces module boundaries (ADR-0172): the context's commands run under the role of the
            // module code that runs them, as the session's own statements do.
            if (sp.GetService<ISqlSessionRoles>() is not null)
                options.AddInterceptors(
                    new SessionRoleCommandInterceptor(enlistment), new SessionRoleConnectionInterceptor(enlistment));
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
                new SqlSessionOptionsExtension(sp.GetRequiredService<IUnitOfWork>()));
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
