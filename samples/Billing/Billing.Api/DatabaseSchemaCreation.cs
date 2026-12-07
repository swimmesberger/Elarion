using Billing.Application.Persistence;

/// <summary>
/// Creates the model's schema when the host starts. This sample is a demo against a fresh Aspire-provisioned database,
/// so it uses <c>EnsureCreated</c> rather than EF migrations — no migration files to maintain. A real application keeps
/// EF migrations as a step source of the migration plan (<c>Elarion.Migrations.EntityFrameworkCore</c>).
/// </summary>
/// <remarks>
/// A hosted service, not code between <c>Build()</c> and <c>Run()</c>: the schema export runs the application until its
/// host starts and starts no hosted service, so it never connects. Registered before the migration plan, because
/// <c>EnsureCreated</c> does nothing once any table exists and the plan creates the outbox table.
/// </remarks>
internal sealed class DatabaseSchemaCreation(IServiceScopeFactory scopes) : IHostedService {
    public async Task StartAsync(CancellationToken cancellationToken) {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BillingDbContext>().Database.EnsureCreatedAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
