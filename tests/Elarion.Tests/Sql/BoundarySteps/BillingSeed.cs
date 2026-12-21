using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Billing;

/// <summary>
/// A seed of Billing that writes Billing's private table through the SQL session of its scope: refused on a host that
/// runs as another module while it serves, written by <c>db seed</c>, whose services do not serve (spec 0089, FR-014).
/// </summary>
internal sealed class BillingSeed : ISeedData {
    public string Description => "a billing invoice";

    public async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
        var session = services.GetRequiredService<ISqlSession>();
        var connection = await session.GetConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO billing.invoices (id, total) VALUES (2, 20) ON CONFLICT (id) DO NOTHING";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
