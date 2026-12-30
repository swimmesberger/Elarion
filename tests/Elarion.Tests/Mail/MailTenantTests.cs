using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Mail;
using Elarion.Mail.Operations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.MultiTenancy;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Mail;

public sealed class SqliteMailTenantStoreTests : MailTenantStoreScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlMailTenantStoreTests : MailTenantStoreScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
    }
}

/// <summary>A store per tenant: a mail waits and ends in the store it was enqueued in, and the test fixture reads one tenant's.</summary>
public abstract class MailTenantStoreScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract TestDatabaseServer Server { get; }

    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task Spec0158_FR044_FR056_AMail_IsInTheStoreOfItsTenant_AndTheFixtureReadsIt() {
        await using var host = new TenantMailHost(this);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.RunInScopeAsync("acme", async (services, ct) =>
            Assert.True((await services.GetRequiredService<IMailer>().EnqueueAsync(new OutgoingMail {
                To = "ada@example.com", Subject = "Welcome", Text = "Start at https://acme.example/start?t=1. Or read https://acme.example/help.",
                Html = "<a href='https://acme.example/start?t=1&amp;x=2'>Start</a>", Confidential = true
            }, ct: ct)).IsSuccess), cancellationToken: Ct);

        host.MailIn("acme").AnswerNext(MailTestAnswer.NoAnswer());
        await host.QueuesIn("acme").RunDueAsync(cancellationToken: Ct);
        Assert.Equal(MailState.Waiting, Assert.Single(await host.MailIn("acme").ListAsync(Ct)).State);
        // Of every store, and without an account of anybody's: it is in doubt, so its time is not over yet.
        await host.Services.GetRequiredService<MailUpkeep>().ExpireAsync(Ct);
        await host.Services.GetRequiredService<MailUpkeep>().PurgeAsync(Ct);

        var mail = Assert.Single(await host.MailIn("acme").ListAsync(Ct));
        Assert.Equal(["https://acme.example/start?t=1", "https://acme.example/help", "https://acme.example/start?t=1&x=2"], mail.Links.Select(static link => link.AbsoluteUri));
        Assert.True(mail.Content.Confidential);
        Assert.Empty(await host.MailIn("globex").ListAsync(Ct));
        await using var own = host.Services.CreateAsyncScope();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => own.ServiceProvider.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(), ct: Ct).AsTask());
        Assert.Contains("A mail is in one of the host's stores", refused.Message);
    }

    [Fact]
    public async Task Spec0158_FR049_EveryOperationInNoTenant_IsRefused_AlsoForWhoHoldsEveryPermission() {
        await using var host = new TenantMailHost(this);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await using var own = host.Services.CreateAsyncScope();
        Assert.Equal(OperationsInNoStore.Of(typeof(MailModule)),
            await OperationsInNoStore.RefusedAsync(own.ServiceProvider, typeof(MailModule), MailOperationErrors.StoreRequired, Ct));
    }

    private sealed class TenantMailHost(MailTenantStoreScenarios scenarios) : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                scenarios.AddTenantStores(services, database);
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
                services.AddSingleton(Protection.ProtectionTestKeys.Ephemeral());
                services.AddSingleton<IPermissionChecker, HoldsEverything>();
                services.AddElarionMail(configure: static options => options.Service = MailService.Capture);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
