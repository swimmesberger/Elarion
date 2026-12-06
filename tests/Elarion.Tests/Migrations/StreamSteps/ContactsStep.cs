using Elarion.Migrations;

namespace Elarion.Tests.Migrations.StreamSteps.Contacts;

/// <summary>
/// A code step under the namespace the Contacts stream of the stream tests owns, so it belongs to that stream
/// (ADR-0143). Runs <paramref name="sql"/> when given.
/// </summary>
internal sealed class ContactsStep(string version, string? sql = null) : ICodeMigration {
    public string Version => version;

    public string Description => "contacts step";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return sql is null ? Task.CompletedTask : context.ExecuteSqlAsync(sql, cancellationToken);
    }
}
