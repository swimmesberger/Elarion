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
        if (elarion.Database is not { IsSql: true })
            throw new InvalidOperationException(
                $"UseDbContext<{typeof(TContext).Name}> puts the context on the SQL session of the host's database: "
                + "call UsePostgreSql or UseSqlite before it.");

        elarion.Services.AddElarionDbContext<TContext>(configure);
        return elarion;
    }
}
