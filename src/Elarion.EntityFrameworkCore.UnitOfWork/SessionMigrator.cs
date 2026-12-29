using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// EF Core's migrator on a context on the SQL session: it writes scripts and compares the model as before, and refuses to
/// migrate outside a unit of work, because the migration plan owns the schema (ADR-0303).
/// </summary>
/// <remarks>
/// Refusing the transaction a migration begins is not enough. On SQLite EF Core takes its migration lock before it begins,
/// as a row it commits at once, and does not release it when the begin fails: every later migration of that database would
/// wait for it without end. So the refusal comes before EF Core has written anything.
/// </remarks>
internal sealed class SessionMigrator(IMigrator inner, IRelationalConnection connection, ICurrentDbContext current) : IMigrator {
    public void Migrate(string? targetMigration = null) {
        RefuseOutsideAUnitOfWork();
        inner.Migrate(targetMigration);
    }

    public Task MigrateAsync(string? targetMigration = null, CancellationToken cancellationToken = default) {
        RefuseOutsideAUnitOfWork();
        return inner.MigrateAsync(targetMigration, cancellationToken);
    }

    public string GenerateScript(
        string? fromMigration = null, string? toMigration = null,
        MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default) {
        return inner.GenerateScript(fromMigration, toMigration, options);
    }

    public bool HasPendingModelChanges() {
        return inner.HasPendingModelChanges();
    }

    private void RefuseOutsideAUnitOfWork() {
        if (connection.CurrentTransaction is null) throw SessionTransactionManager.Refusal(current.Context);
    }
}
