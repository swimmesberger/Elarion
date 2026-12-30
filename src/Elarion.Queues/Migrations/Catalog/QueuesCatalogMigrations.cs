using Elarion.Migrations;

namespace Elarion.Queues.Migrations.Catalog;

/// <summary>
/// The migration stream of the queues in the application's own store, where the host keeps a store per tenant: the same
/// tables under names of their own (<see cref="QueueTables.Own"/>).
/// </summary>
internal static class QueuesCatalogMigrations {
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Queues.Catalog",
        HistoryTableName = "elarion_catalog_queues_schema_history",
        Scopes = [new MigrationStreamScope(typeof(QueuesCatalogMigrations).Assembly, typeof(QueuesCatalogMigrations).Namespace)],
        Store = MigrationStore.Own
    };
}

/// <summary>Version 1: what <see cref="QueueTablesMigration"/> creates in every other store.</summary>
internal sealed class QueueCatalogTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the queue tables of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Tables(context, QueueTables.OwnMessages, QueueTables.OwnWorkers, QueueTables.OwnStates),
            cancellationToken);
    }
}

/// <summary>Version 2: what <see cref="QueueExpiryMigration"/> adds in every other store.</summary>
internal sealed class QueueCatalogExpiryMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Let messages of the application's own store expire and be taken from outside";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Expiry(context, QueueTables.OwnMessages), cancellationToken);
    }
}

/// <summary>Version 3: what <see cref="QueueUnreadableMigration"/> adds in every other store.</summary>
internal sealed class QueueCatalogUnreadableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Let messages of the application's own store that a node cannot read wait for one that can";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Unreadable(context, QueueTables.OwnMessages), cancellationToken);
    }
}

/// <summary>Version 4: what <see cref="QueueKeysMigration"/> adds in every other store.</summary>
internal sealed class QueueCatalogKeysMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Let one key of a queue of the application's own store be held";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(QueuesMigrations.Keys(context, QueueTables.OwnKeys), cancellationToken);
    }
}

/// <summary>Version 5: what <see cref="QueueWithoutTenantMigration"/> does in every other store.</summary>
internal sealed class QueueCatalogWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a message of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return QueuesMigrations.WithoutTenantAsync(context, QueueTables.OwnMessages, cancellationToken);
    }
}
