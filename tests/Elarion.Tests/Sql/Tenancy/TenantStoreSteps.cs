using System.Collections.Concurrent;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.SqlTenancy.Steps;

/// <summary>The tenant's steps of the test plan: a stream of the tenant's set, in this namespace.</summary>
internal static class TenantSteps {
    public static readonly MigrationStream Stream = new() {
        Name = "Contacts",
        HistoryTableName = "contacts_history",
        Scopes = [new MigrationStreamScope(typeof(TenantSteps).Assembly, typeof(TenantSteps).Namespace)]
    };
}

/// <summary>Version 1: the contacts table, on PostgreSQL or SQLite.</summary>
internal sealed class ContactsTableStep : ICodeMigration {
    public string Version => "1";

    public string Description => "contacts table";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("CREATE TABLE contacts (id VARCHAR(40) PRIMARY KEY, name TEXT NOT NULL)",
            cancellationToken);
    }
}

/// <summary>Version 3, which only a newer node's plan has: a column more.</summary>
internal sealed class ContactsEmailStep : ICodeMigration {
    public string Version => "3";

    public string Description => "contacts email";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("ALTER TABLE contacts ADD COLUMN email TEXT", cancellationToken);
    }
}

/// <summary>
/// Version 2, a step that fails while <see cref="StepProbe.Failing"/> is set: a provisioning that stops half way.
/// It records which data source the step scope's SQL session would open, to show the scope is inside the tenant.
/// </summary>
internal sealed class FlakyStep(StepProbe probe) : ICodeMigration {
    public string Version => "2";

    public string Description => "flaky";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        probe.Seen.Add(context.Services.GetRequiredService<ISqlDatabase>().GetDataSource().ConnectionString);
        if (probe.Failing) throw new InvalidOperationException("The step failed on purpose.");
        return Task.CompletedTask;
    }
}

/// <summary>Required data of the tenant's set: a contact every store starts with.</summary>
internal sealed class OwnerContact : IRequiredData {
    public string Revision => "1";

    public string Description => "owner contact";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            "INSERT INTO contacts (id, name) VALUES ('owner', 'Owner') ON CONFLICT (id) DO NOTHING", cancellationToken);
    }
}

/// <summary>What the flaky step does and saw.</summary>
internal sealed class StepProbe {
    public bool Failing { get; set; }

    public ConcurrentBag<string> Seen { get; } = [];
}
