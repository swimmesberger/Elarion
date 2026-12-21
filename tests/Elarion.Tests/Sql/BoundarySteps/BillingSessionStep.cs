using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Billing;

/// <summary>
/// A code step of the Billing stream that does not use the plan's connection: it resolves an <see cref="ISqlSession"/>
/// from the step's scope, whose statements run on a connection of their own, as the login: the stream's role owns what it
/// creates once the stream completes (ADR-0248).
/// </summary>
internal sealed class BillingSessionStep(string version, string sql) : ICodeMigration {
    public string Version => version;

    public string Description => "billing step through the SQL session";

    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        var session = context.Services.GetRequiredService<ISqlSession>();
        var connection = await session.GetConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
