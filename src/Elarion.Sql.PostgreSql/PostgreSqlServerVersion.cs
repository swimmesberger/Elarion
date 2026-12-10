using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The oldest PostgreSQL server Elarion supports (ADR-0177): 16, whose <c>EXPLAIN (GENERIC_PLAN)</c> the schema
/// snapshot's described statements rest on. The database commands refuse an older server before they change anything.
/// </summary>
internal static class PostgreSqlServerVersion {
    /// <summary>The oldest supported server, as <c>server_version_num</c> counts it.</summary>
    public const int Minimum = 160000;

    /// <summary>Refuses the server of the open <paramref name="connection"/> when it is older than <see cref="Minimum"/>.</summary>
    public static void EnsureSupported(NpgsqlConnection connection) {
        ArgumentNullException.ThrowIfNull(connection);
        EnsureSupported(connection.PostgreSqlVersion, connection.ServerVersion);
    }

    /// <summary>
    /// Refuses a server older than <see cref="Minimum"/>, naming the version found: <paramref name="version"/> as Npgsql
    /// parsed it, <paramref name="reported"/> as the server reported it.
    /// </summary>
    /// <exception cref="NotSupportedException">The server is older than PostgreSQL 16.</exception>
    public static void EnsureSupported(Version version, string reported) {
        ArgumentNullException.ThrowIfNull(version);
        var number = version.Major * 10000 + Math.Max(version.Minor, 0);
        if (number >= Minimum) return;

        throw new NotSupportedException(
            $"Elarion supports PostgreSQL 16 or later, and the server runs PostgreSQL {reported} "
            + $"(server_version_num {number}). Upgrade the server; the schema snapshot describes statements with "
            + "EXPLAIN (GENERIC_PLAN), which PostgreSQL 16 introduced (ADR-0177).");
    }
}
