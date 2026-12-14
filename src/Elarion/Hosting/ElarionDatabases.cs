using Elarion.Abstractions.Hosting;

namespace Elarion.Hosting;

/// <summary>The names of the databases, as the start check and the host requirements say them.</summary>
internal static class ElarionDatabases {
    public static string Display(ElarionDatabaseKind kind) {
        return kind switch {
            ElarionDatabaseKind.PostgreSql => "PostgreSQL",
            ElarionDatabaseKind.Sqlite => "SQLite",
            ElarionDatabaseKind.InMemory => "the in-memory stand-ins",
            _ => kind.ToString()
        };
    }
}
