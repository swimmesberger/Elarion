using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Whether a connection leads to one session of the server, so that what is set for the session stays with it (ADR-0321).
/// </summary>
internal static class ServerSession {
    /// <summary>
    /// Whether the server process that runs the statements of <paramref name="connection"/> is the one that answered its
    /// login. PostgreSQL names its own process there; a pooler or proxy answers with a number it makes up, whether it
    /// shares sessions between clients or not.
    /// </summary>
    public static async Task<bool> IsOwnAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is int process && process == connection.ProcessID;
    }
}
