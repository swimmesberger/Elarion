using Elarion.Migrations;

namespace Elarion.Tests.SqlMapping.Search.ModuleSteps;

/// <summary>The first migration of a module, in a namespace of its own, which its stream owns.</summary>
internal sealed class AccountsTable : ICodeMigration {
    public string Version => "1";

    public string Description => "Create the accounts";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE accounts.accounts (
                name text NOT NULL, search text NOT NULL GENERATED ALWAYS AS (elarion_search_text(name)) STORED);
            """, cancellationToken);
    }
}
