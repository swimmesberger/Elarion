using Elarion.Migrations;

namespace Elarion.Tests.Migrations.StreamSteps.Billing;

/// <summary>A code step under the namespace the Billing stream of the stream tests owns (ADR-0143).</summary>
internal sealed class BillingStep(string version) : ICodeMigration {
    public string Version => version;

    public string Description => "billing step";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
