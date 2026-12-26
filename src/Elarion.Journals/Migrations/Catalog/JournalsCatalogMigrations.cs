using Elarion.Migrations;

namespace Elarion.Journals.Migrations.Catalog;

/// <summary>
/// The migration stream of the journals in the application's own store, where the host keeps a store per tenant: the same
/// tables under names of their own (<see cref="JournalTables.Own"/>).
/// </summary>
internal static class JournalsCatalogMigrations {
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Journals.Catalog",
        HistoryTableName = "elarion_catalog_journals_schema_history",
        Scopes = [new MigrationStreamScope(typeof(JournalsCatalogMigrations).Assembly, typeof(JournalsCatalogMigrations).Namespace)],
        Store = MigrationStore.Catalog
    };
}

/// <summary>Version 1: what <see cref="JournalTablesMigration"/> creates in every other store.</summary>
internal sealed class JournalCatalogTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the journal tables of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JournalsMigrations.Tables(context, JournalTables.Own), cancellationToken);
    }
}
