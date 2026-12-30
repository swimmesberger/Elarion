using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Jobs.Migrations.Catalog;

/// <summary>
/// The migration stream of the application's own job store (spec 0070, FR-009): where the host keeps several stores, the
/// jobs of the whole application are kept in its own, with a history of their own,
/// <c>elarion_catalog_jobs_schema_history</c>. Its tables have names of their own, because the database commands that
/// build a throwaway database run the steps of every stream on one database.
/// </summary>
internal static class JobsCatalogMigrations {
    /// <summary>The stream, registered by <c>AddElarionJobs</c> on a host that keeps several stores.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Jobs.Catalog",
        HistoryTableName = "elarion_catalog_jobs_schema_history",
        Scopes = [new MigrationStreamScope(typeof(JobsCatalogMigrations).Assembly, typeof(JobsCatalogMigrations).Namespace)],
        Store = MigrationStore.Own
    };
}

/// <summary>Version 1 of the stream: creates the job tables of the application's own store.</summary>
internal sealed class JobsCatalogTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the job tables of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            JobsMigrations.Tables(context, "elarion_catalog_jobs", "elarion_catalog_job_schedules", "elarion_catalog_job_once"),
            cancellationToken);
    }
}

/// <summary>Version 2 of the stream: what a job was enqueued for by its resource, and in which trace.</summary>
internal sealed class JobsCatalogParentAndTraceMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Keep the resource of a job's parent and its trace in the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(JobsMigrations.ParentAndTrace(context, "elarion_catalog_jobs"), cancellationToken);
    }
}

/// <summary>Version 3 of the stream: what <see cref="JobsWithoutTenantMigration"/> does in every other store.</summary>
internal sealed class JobsCatalogWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a job of the application's own store";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return JobsMigrations.WithoutTenantAsync(context, "elarion_catalog_jobs", "elarion_catalog_job_once", cancellationToken);
    }
}
