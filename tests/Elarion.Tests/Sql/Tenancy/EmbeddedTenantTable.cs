using Elarion.Migrations;
using Elarion.Sql;

namespace Elarion.Tests.SqlTenancy.Steps;

/// <summary>
/// A later version of the tenant's plan whose step uses the scope's session, on the connections that serve the tenant, and
/// creates a type afterwards.
/// </summary>
internal sealed class EmbeddedTenantTable : ICodeMigration {
    public string Version => "4";

    public string Description => "embedded words";

    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        await context.GetRequiredService<ISqlSession>().QueryValueAsync<int>($"SELECT 1", cancellationToken);
        await context.ExecuteSqlAsync(
            """
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE embedded_words (id uuid PRIMARY KEY, embedding vector(3) NOT NULL);
            """, cancellationToken);
    }
}
