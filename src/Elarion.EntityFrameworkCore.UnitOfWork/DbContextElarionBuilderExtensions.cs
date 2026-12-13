using Elarion.EntityFrameworkCore.UnitOfWork;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The EF Core context of the composition entry (ADR-0152).</summary>
public static class DbContextElarionBuilderExtensions {
    /// <summary>
    /// Registers <typeparamref name="TContext"/> on the SQL session of the database the host named
    /// (<c>UsePostgreSql</c>, <c>UseSqlite</c>), so it commits with the session and the framework stores.
    /// <paramref name="configure"/> chooses the EF Core provider over the session's connection, for example
    /// <c>(options, connection) =&gt; options.UseNpgsql(connection)</c>: Elarion references no EF Core provider, so the
    /// host names it. Name the database first.
    /// </summary>
    /// <typeparam name="TContext">The application's context.</typeparam>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Chooses the EF Core provider over the session's connection.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseDbContext<
        [DynamicallyAccessedMembers(DbContextServiceCollectionExtensions.ContextMembers)] TContext>(
        this IElarionBuilder elarion,
        Action<DbContextOptionsBuilder, DbConnection> configure)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        RequireSqlDatabase(elarion, $"UseDbContext<{typeof(TContext).Name}> puts the context on the SQL session of the host's database");

        elarion.Services.AddElarionDbContext<TContext>(configure);
        return elarion;
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> on the SQL session of the database the host named, created with the EF
    /// Core provider the host named with <see cref="UseDbContextProvider"/> and then with <paramref name="configure"/>,
    /// as a packaged module's context is (ADR-0203). On SQLite a table in a schema is named <c>{schema}_{name}</c>.
    /// </summary>
    /// <typeparam name="TContext">The application's context.</typeparam>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Options that do not depend on the database, such as a naming convention.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseDbContext<
        [DynamicallyAccessedMembers(DbContextServiceCollectionExtensions.ContextMembers)] TContext>(
        this IElarionBuilder elarion,
        Action<DbContextOptionsBuilder>? configure = null)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(elarion);
        RequireSqlDatabase(elarion, $"UseDbContext<{typeof(TContext).Name}> puts the context on the SQL session of the host's database");

        elarion.Services.AddElarionDbContext<TContext>(configure);
        return elarion;
    }

    /// <summary>
    /// Names the EF Core provider of the host's database, for every context registered without one: the packaged
    /// modules' contexts (<c>AddElarionDbContext&lt;T&gt;()</c>) and <c>UseDbContext&lt;T&gt;()</c>. The delegate chooses
    /// the provider over the session's connection, with the provider options those contexts share; a naming convention
    /// belongs on a context, not here. Name the database first, and the provider once (ADR-0203).
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Chooses the EF Core provider over the session's connection.</param>
    /// <returns>The composition, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The host names no SQL database yet, or named the provider already.</exception>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion =&gt; elarion
    ///     .UsePostgreSql(builder.Configuration.GetConnectionString("app"))
    ///     .UseDbContextProvider((options, connection) =&gt; options.UseNpgsql(connection)));
    /// </code>
    /// </example>
    public static IElarionBuilder UseDbContextProvider(
        this IElarionBuilder elarion,
        Action<DbContextOptionsBuilder, DbConnection> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        RequireSqlDatabase(elarion, "UseDbContextProvider names the EF Core provider of the host's database");

        elarion.Services.AddElarionDbContextProvider(configure);
        return elarion;
    }

    private static void RequireSqlDatabase(IElarionBuilder elarion, string what) {
        if (elarion.Database is not { IsSql: true })
            throw new InvalidOperationException($"{what}: call UsePostgreSql or UseSqlite before it.");
    }
}
