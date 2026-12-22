using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Billing;

/// <summary>
/// A code step of the Billing stream that goes past both the plan's connection and the SQL session: it opens a connection
/// of the application's data source itself, so what it creates is the login's until the stream completes (spec 0089,
/// FR-009).
/// </summary>
internal sealed class BillingLoginStep(string version, string sql) : ICodeMigration {
    public string Version => version;

    public string Description => "billing step on a connection of its own";

    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        var dataSource = context.Services.GetRequiredService<NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
