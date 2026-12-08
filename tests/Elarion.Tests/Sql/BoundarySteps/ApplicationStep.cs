using Elarion.Migrations;

namespace Elarion.Tests.SqlMapping.BoundarySteps;

/// <summary>
/// A code step in no module's namespace of the module boundary tests: it belongs to the application's stream (ADR-0143)
/// and runs as the application's role (ADR-0172).
/// </summary>
internal sealed class ApplicationStep(string version, string sql) : ICodeMigration {
    public string Version => version;

    public string Description => "application step";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
