using Elarion.Sql;
using Elarion.Sql.Sqlite;
using System.Data.Common;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The SQLite database of the composition entry (ADR-0152).</summary>
public static class SqliteElarionBuilderExtensions {
    /// <summary>
    /// Names the host's database: SQLite, at <paramref name="connectionString"/>. Registers the data source and the
    /// scoped SQL session that is the unit of work of every request (ADR-0142). <see langword="null"/> is accepted so
    /// the host can be built without it; such a host refuses to start.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="connectionString">The connection string.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseSqlite(this IElarionBuilder elarion, string? connectionString) {
        ArgumentNullException.ThrowIfNull(elarion);
        var named = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
        elarion.UseDatabase(new ElarionDatabase { Kind = ElarionDatabaseKind.Sqlite, ConnectionString = named });
        if (named is not null) {
            elarion.Services.AddElarionSqlite(named);
            return elarion;
        }

        // Built, never connected: the start check names the missing connection string before anything resolves this.
        elarion.Services.TryAddSingleton<DbDataSource>(static _ => throw new InvalidOperationException(
            "The host names a SQLite database without a connection string."));
        elarion.Services.AddElarionSqlDatabase(static sp => sp.GetRequiredService<DbDataSource>());
        return elarion;
    }
}
