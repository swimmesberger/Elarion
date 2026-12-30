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

/// <summary>One instance that serves several tenants, each with a mail account of its own (spec 0158, FR-036 to FR-039, FR-056).</summary>
public sealed class MailTenantRowsTests(MailSqliteFixture sqlite) : IClassFixture<MailSqliteFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0158_FR036_FR039_FR056_WithRowsPerTenant_EachHasItsAccount_AndOneThatIsAwayDelaysNoOther() {
        await using var test = await StartAsync();
        test.Service.During = request => request.Text("from") == "acme@example.com"
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
            : Task.CompletedTask;
        for (var number = 0; number < 5; number++) await SendAsync(test, "acme", $"{number}");
        var globex = await SendAsync(test, "globex", "9", "invoice/9");
        // The same once-key is another mail for another tenant, and for none.
        var acme = await SendAsync(test, "acme", "9", "invoice/9");
        Assert.NotEqual(globex, acme);
        await test.RunAsync();

        Assert.Equal(["acme@example.com", "globex@example.com"], test.Service.Sends.Select(static send => send.Text("from")).Order());
        Assert.Equal("Invoice 9", Assert.Single(test.Service.Taken).Value.Text("subject"));
        // Each tenant sees its own mails; the application itself sees all.
        Assert.Equal([globex], await FindAsync(test, "globex", globex, acme));
        Assert.Equal([acme], await FindAsync(test, "acme", globex, acme));
        Assert.Equal(2, (await FindAsync(test, null, globex, acme)).Count);
        Assert.False(await test.InScopeAsync(services => {
            services.GetRequiredService<ITenantContext>().Scope("globex");
            return services.GetRequiredService<IMailer>().CancelAsync(acme, Ct).AsTask();
        }));
    }

    [Fact]
    public async Task Spec0158_FR037_ATenantWithoutAnAccount_CannotEnqueue() {
        await using var test = await StartAsync();
        await test.InScopeAsync(async services => {
            services.GetRequiredService<ITenantContext>().Scope("initech");
            Assert.Equal(MailErrorCodes.NoAccount, (await services.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(), ct: Ct)).Error.Code);
            return true;
        });
    }

    private async Task<MailTestHost> StartAsync() {
        var plan = MailTestHost.Plan(new MailTestSetup { Services = MailTenantAccounts.Add });
        var host = await sqlite.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }

    private static Task<Guid> SendAsync(MailTestHost test, string tenant, string number, string? onceKey = null) {
        return test.InScopeAsync(async services => {
            services.GetRequiredService<ITenantContext>().Scope(tenant);
            return (await services.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(number), new MailSendOptions { OnceKey = onceKey }, Ct)).Value.Id;
        });
    }

    private static Task<IReadOnlyList<Guid>> FindAsync(MailTestHost test, string? tenant, params Guid[] ids) {
        return test.InScopeAsync<IReadOnlyList<Guid>>(async services => {
            if (tenant is not null) services.GetRequiredService<ITenantContext>().Scope(tenant);
            return [.. (await services.GetRequiredService<IMailer>().FindAsync(ids, Ct)).Select(static mail => mail.Id)];
        });
    }
}

/// <summary>The account of the scope's tenant.</summary>
internal sealed class MailTenantAccounts(ITenantContext tenant) : IMailAccounts {
    public static void Add(IServiceCollection services) {
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
        services.AddScoped<IMailAccounts, MailTenantAccounts>();
    }

    public ValueTask<MailAccount?> GetAsync(CancellationToken ct = default) {
        return new ValueTask<MailAccount?>(tenant.TenantId is not ("acme" or "globex")
            ? null
            : new MailAccount { Service = MailService.Resend, Name = tenant.TenantId, ApiKey = MailServiceStandIn.ApiKey, From = $"{tenant.TenantId}@example.com" });
    }
}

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
        Assert.Contains("Enter the tenant first", refused.Message);
    }

    [Fact]
    public async Task Spec0158_FR049_EveryOperationInNoTenant_IsRefused_AlsoWithThePermissionForAllTenants() {
        await using var host = new TenantMailHost(this);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await using var own = host.Services.CreateAsyncScope();
        Assert.Equal(OperationsInNoTenant.Of(typeof(MailModule)),
            await OperationsInNoTenant.RefusedAsync(own.ServiceProvider, typeof(MailModule), MailOperationErrors.TenantRequired, Ct));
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
