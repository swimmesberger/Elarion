using Elarion.Abstractions.MultiTenancy;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.SqlTenancy.Steps;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A node of a test application on a store per tenant: the tenant's plan (the contacts table, a flaky step, the owner
/// contact as required data, and on a newer node the email column), registered by the provider's own call.
/// </summary>
internal sealed class TenantHost : IAsyncDisposable {
    private TenantHost(ServiceProvider services, StepProbe probe) {
        Services = services;
        Probe = probe;
    }

    public ServiceProvider Services { get; }

    public StepProbe Probe { get; }

    public ITenantStores Stores => Services.GetRequiredService<ITenantStores>();

    public ITenantCatalog Catalog => Services.GetRequiredService<ITenantCatalog>();

    public ITenantLoop Loop => Services.GetRequiredService<ITenantLoop>();

    /// <param name="register">The provider's registration of the store per tenant.</param>
    /// <param name="newer">Whether the node runs the newer plan, with the email column.</param>
    public static TenantHost Create(Action<IServiceCollection> register, bool newer = false) {
        var services = Register(register, newer);
        var provider = services.BuildServiceProvider();
        return new TenantHost(provider, provider.GetRequiredService<StepProbe>());
    }

    /// <summary>The registrations of <see cref="Create"/>, for a test that builds its providers itself (the commands).</summary>
    public static ServiceCollection Register(Action<IServiceCollection> register, bool newer = false) {
        var services = new ServiceCollection();
        // No resolver in a test: each scope enters its tenant itself.
        services.AddSingleton<ITenantResolver>(new NoTenant());
        register(services);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(TenantSteps.Stream);
        });
        services.AddCodeMigration<ContactsTableStep>();
        services.AddSingleton<ICodeMigration>(sp => new FlakyStep(sp.GetRequiredService<StepProbe>()));
        if (newer) services.AddCodeMigration<ContactsEmailStep>();
        services.AddRequiredData<OwnerContact>();
        services.AddSingleton(new StepProbe());
        return services;
    }

    /// <summary>Runs the host's migration plan: the catalog's steps, then every active tenant's.</summary>
    public Task MigrateAsync(CancellationToken cancellationToken) {
        return Services.GetRequiredService<IMigrationRunner>().MigrateAsync(cancellationToken);
    }

    /// <summary>A request scope inside <paramref name="tenantId"/>, as a resolver or a handler would enter it.</summary>
    public AsyncServiceScope Enter(string? tenantId) {
        var scope = Services.CreateAsyncScope();
        if (tenantId is not null) scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
        return scope;
    }

    /// <summary>The contacts of <paramref name="tenantId"/>'s store, by id.</summary>
    public async Task<List<string>> ContactsAsync(string tenantId, CancellationToken cancellationToken) {
        await using var scope = Enter(tenantId);
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var connection = await session.GetConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM contacts ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>Adds a contact to <paramref name="tenantId"/>'s store through the scope's SQL session.</summary>
    public async Task AddContactAsync(string tenantId, string id, CancellationToken cancellationToken) {
        await using var scope = Enter(tenantId);
        await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({id}, {id})", cancellationToken);
    }

    public ValueTask DisposeAsync() {
        return Services.DisposeAsync();
    }

    private sealed class NoTenant : ITenantResolver {
        public string? Resolve() {
            return null;
        }
    }
}
