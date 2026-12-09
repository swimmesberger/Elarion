using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The tables of the <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> records of the loaded assemblies
/// (ADR-0190), with their tenant columns: what <c>db migrate</c> gives row-level security under
/// <c>EnforceTenantRows()</c>. An assembly registers its tables when the runtime loads it.
/// </summary>
/// <remarks>
/// An assembly is registered when the runtime loads it, so the tables of an assembly the application has not touched by
/// the time a command runs are missing; the host's registrations load the assemblies of its modules.
/// </remarks>
public static class SqlTenantTables {
    private static readonly Lock Gate = new();
    private static volatile KeyValuePair<string, SqlTenantColumn>[] _tables = [];

    /// <summary>The registered tables, by name as the record names them, with their tenant columns.</summary>
    public static IReadOnlyList<KeyValuePair<string, SqlTenantColumn>> All => _tables;

    /// <summary>Registers a tenant-scoped table. Called by the generated module initializer, not by application code.</summary>
    /// <param name="table">The table, as the record names it.</param>
    /// <param name="column">Its tenant column.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(string table, SqlTenantColumn column) {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentNullException.ThrowIfNull(column);
        lock (Gate) {
            if (_tables.Any(entry => entry.Key == table)) return;

            _tables = [.. _tables.Append(new KeyValuePair<string, SqlTenantColumn>(table, column))
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)];
        }
    }
}
