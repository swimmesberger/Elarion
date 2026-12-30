using Elarion.Migrations;

namespace Elarion.TenantColumns;

/// <summary>
/// The column <c>tenant_id</c> that a package's table had before a tenant became a store (ADR-0327), compiled into each package whose
/// migrations drop it.
/// </summary>
internal static class TenantColumn {
    /// <summary>
    /// Refuses the step while the rows of several tenants are in <paramref name="table"/>: without the column nobody could tell them
    /// apart. The rows of one tenant are that of a store of its own, or of an instance for one tenant, and stay as they are.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table has the rows of several tenants.</exception>
    public static async Task ThrowIfSharedAsync(MigrationStepContext context, string table, CancellationToken cancellationToken) {
        await using var command = context.Connection.CreateCommand();
        command.Transaction = context.Transaction;
        command.CommandText = $"SELECT count(*) FROM (SELECT DISTINCT tenant_id FROM {table} WHERE tenant_id <> '' LIMIT 2) AS tenants";
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture) < 2) return;

        throw new InvalidOperationException(
            $"The table {table} holds the rows of several tenants, and a tenant has a store of its own now (ADR-0327). Move the rows of each "
            + "tenant to its store, or delete them, and start again. Nothing was changed.");
    }
}
