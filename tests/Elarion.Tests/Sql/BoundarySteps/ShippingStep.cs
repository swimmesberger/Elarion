using Elarion.Migrations;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Shipping;

/// <summary>
/// A code step under the namespace the Shipping stream of the module boundary tests owns, so it belongs to that stream
/// (ADR-0143), and the type the tests run Shipping's code as (ADR-0172).
/// </summary>
internal sealed class ShippingStep(string version, string sql) : ICodeMigration {
    public string Version => version;

    public string Description => "shipping step";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
