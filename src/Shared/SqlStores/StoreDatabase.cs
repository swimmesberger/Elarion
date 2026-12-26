using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Elarion.Migrations;

namespace Elarion.Sql.Stores;

/// <summary>
/// What the framework stores written on the SQL session share (ADR-0145), compiled into each store package: the
/// database they run on and how their migration stream joins the plan.
/// </summary>
internal static class StoreDatabase {
    /// <summary>
    /// Refuses a database other than PostgreSQL in a store's migration step, so a host on another provider learns at
    /// its first start which store needs PostgreSQL, instead of failing on the first claim.
    /// </summary>
    /// <param name="connection">The migration plan's connection.</param>
    /// <param name="store">The store, as the message names it ("The Elarion audit trail").</param>
    /// <param name="reason">Why the store needs PostgreSQL, as the message's parenthesis says it.</param>
    /// <exception cref="NotSupportedException">The connection is not an Npgsql connection.</exception>
    public static void ThrowUnlessPostgreSql(
        DbConnection connection,
        string store,
        string reason = "its claims rely on PostgreSQL's row and advisory locks") {
        ArgumentNullException.ThrowIfNull(connection);

        // By namespace, as Elarion.Sql detects Npgsql: the store packages take no driver dependency.
        if (connection.GetType().FullName?.StartsWith("Npgsql.", StringComparison.Ordinal) == true) return;

        throw new NotSupportedException(
            $"{store} keeps its table on PostgreSQL ({reason}), but the " +
            $"migration plan runs on a {connection.GetType().FullName} connection. Run the host on PostgreSQL " +
            "(AddElarionPostgreSql), or leave the store out of this host.");
    }

    /// <summary>
    /// The database of a store that keeps its table on PostgreSQL or SQLite (ADR-0145, part 2: the stores whose
    /// statements both databases run, settings and web push), told from the connection's type. Any other database is
    /// refused, so a host on another provider learns at its first start which store cannot run there.
    /// </summary>
    /// <param name="connection">The migration plan's connection, or the session's.</param>
    /// <param name="store">The store, as the message names it ("The Elarion settings store").</param>
    /// <returns>The database the connection talks to.</returns>
    /// <exception cref="NotSupportedException">The connection is neither an Npgsql nor a Microsoft.Data.Sqlite one.</exception>
    public static StoreProvider PostgreSqlOrSqlite(DbConnection connection, string store) {
        ArgumentNullException.ThrowIfNull(connection);

        // By namespace, as Elarion.Sql detects its providers: the store packages take no driver dependency.
        var type = connection.GetType().FullName;
        if (type?.StartsWith("Npgsql.", StringComparison.Ordinal) == true) return StoreProvider.PostgreSql;
        if (type?.StartsWith("Microsoft.Data.Sqlite.", StringComparison.Ordinal) == true) return StoreProvider.Sqlite;

        throw new NotSupportedException(
            $"{store} keeps its tables on PostgreSQL or SQLite, but the migration plan runs on a {type} connection. " +
            "Run the host on PostgreSQL (AddElarionPostgreSql) or SQLite (AddElarionSqlite), or leave the store out " +
            "of this host.");
    }

    /// <summary>
    /// Whether <paramref name="exception"/> says that a table or a column is not there: the store's migrations did not run,
    /// or the database is behind the build. PostgreSQL's 42P01 and 42703; SQLite's own text, as its driver keeps the code in
    /// a type of its own.
    /// </summary>
    public static bool IsMissingTableOrColumn(Exception exception) {
        return exception is DbException { SqlState: "42P01" or "42703" }
               || (exception is DbException
                   && exception.GetType().FullName?.StartsWith("Microsoft.Data.Sqlite.", StringComparison.Ordinal) == true
                   && (exception.Message.Contains("no such table", StringComparison.Ordinal)
                       || exception.Message.Contains("no such column", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Registers a store's migration stream and its steps with the host's migration plan. Safe to call twice: the
    /// stream is registered once.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="stream">The store's stream, a static instance.</param>
    public static void AddStream(IServiceCollection services, MigrationStream stream) {
        if (services.Any(descriptor => ReferenceEquals(descriptor.ImplementationInstance, stream))) return;

        services.AddElarionMigrationStream(stream);
    }
}

/// <summary>The databases a store on the SQL session can keep its tables on.</summary>
internal enum StoreProvider {
    /// <summary>PostgreSQL, through Npgsql.</summary>
    PostgreSql,

    /// <summary>SQLite, through Microsoft.Data.Sqlite.</summary>
    Sqlite
}
