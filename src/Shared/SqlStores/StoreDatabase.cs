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
    /// <param name="store">The store, as the message names it ("The Elarion outbox").</param>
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
