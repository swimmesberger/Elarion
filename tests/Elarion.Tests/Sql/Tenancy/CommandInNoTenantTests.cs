using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Serialization;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A command in no tenant under a store per tenant (spec 0033, FR-004): its unit of work has no database, so it holds no
/// transaction. What works on the catalog runs, a statement for a tenant's store is refused as before, and nothing takes
/// such a unit of work for one that rolls back.
/// </summary>
public sealed class CommandInNoTenantTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_no_tenant_" + Guid.CreateVersion7().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TenantHost> HostAsync() {
        var host = TenantHost.Create(services => {
            services.AddElarionNodeHints();
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("north", cancellationToken: Ct);
        return host;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0033_FR004_ACommandOnTheCatalog_Runs_AndAStatementOfTheSessionIsRefused(bool systemScope) {
        await using var host = await HostAsync();
        await using var scope = host.Enter(null);
        using var _ = systemScope ? scope.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope() : null;
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        var result = await InTransactionAsync(scope.ServiceProvider, async () => {
            session.CurrentTransaction.Should().BeNull();
            (await scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>()
                .QueryValueAsync<long>($"SELECT count(*) FROM elarion_tenants", Ct)).Should().Be(1);
            var statement = () => session.ExecuteAsync($"SELECT 1", Ct);
            (await statement.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason
                .Should().Be(systemScope ? TenantStoreRefusal.SystemScope : TenantStoreRefusal.NoTenant);
        });

        result.IsSuccess.Should().BeTrue();
    }

    // There is no commit the hint could go with, so an eviction (ADR-0301) or a changed setting is told right away.
    [Fact]
    public async Task Spec0033_FR004_AHintOfACommandWithoutADatabase_IsTold_AndNotKeptForACommitThatNeverComes() {
        await using var host = await HostAsync();
        await using var scope = host.Enter(null);
        var heard = new HeardTexts();
        await using var _ = scope.ServiceProvider.GetRequiredService<INodeHints>().Listen("no-tenant", heard);
        var hints = scope.ServiceProvider.GetRequiredService<ICommitHints>();

        await InTransactionAsync(scope.ServiceProvider, async () => {
            await hints.SendAsync("no-tenant", "with", Ct);
            hints.SendAfterCommit("no-tenant", "after");
        });

        heard.Texts.Should().Equal("with", "after");
    }

    [Fact]
    public async Task Spec0033_FR004_ATenantEnteredInsideTheCommand_IsRefused_RatherThanWrittenWithoutATransaction() {
        await using var host = await HostAsync();
        await using var scope = host.Enter(null);
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();

        await InTransactionAsync(scope.ServiceProvider, async () => {
            using var _ = tenant.Scope("north");
            var write = () => session.ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ('w', 'Wile')", Ct);
            (await write.Should().ThrowAsync<InvalidOperationException>()).Which.Message
                .Should().Contain("began in a scope in no store").And.Contain("a scope of its own");
        });

        // After the command the scope works in the tenant as any other.
        using (tenant.Scope("north")) await session.ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ('w', 'Wile')", Ct);
        (await host.ContactsAsync("north", Ct)).Should().Equal("owner", "w");
    }

    [Fact]
    public async Task Spec0033_FR004_ATenantThatIsNotServed_IsStillRefusedAtTheBeginning() {
        await using var host = await HostAsync();
        await using var scope = host.Enter("unknown");

        var begin = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
            .BeginAsync(UnitOfWorkOptions.Default, Ct).AsTask();

        (await begin.Should().ThrowAsync<TenantStoreUnavailableException>()).Which.Reason
            .Should().Be(TenantStoreRefusal.UnknownTenant);
    }

    [Fact]
    public async Task Spec0033_FR004_ACommandInATenant_KeepsItsTransaction() {
        await using var host = await HostAsync();
        await using var scope = host.Enter("north");
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);

        session.CurrentTransaction.Should().NotBeNull();
        unit.RollsBack.Should().BeTrue();
        unit.OwnsTransaction.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0033_FR004_APreviewInNoTenant_IsRefused_AndRunsNothing() {
        await using var host = await HostAsync();
        await using var scope = host.Enter(null);
        var handler = new Handler<PreviewedCommand, PreviewedOutcome>(static () => Task.CompletedTask, new PreviewedOutcome());
        var preview = new PreviewDecorator<PreviewedCommand, Result<PreviewedOutcome>, PreviewedOutcome>(
            handler, scope.ServiceProvider.GetRequiredService<IUnitOfWork>(), null!);

        var result = await preview.HandleAsync(new PreviewedCommand { Preview = true }, Ct);

        result.Error.Code.Should().Be(ErrorCodes.PreviewUnsupported);
        result.Error.Message.Should().Contain("in no store");
        handler.Calls.Should().Be(0);
    }

    private static async Task<Result<string>> InTransactionAsync(IServiceProvider services, Func<Task> body) {
        return await new TransactionDecorator<PreviewedCommand, Result<string>>(
            new Handler<PreviewedCommand, string>(body, "ok"), services.GetRequiredService<IUnitOfWork>(), [], [])
            .HandleAsync(new PreviewedCommand(), Ct);
    }

    private sealed class HeardTexts : INodeHintListener {
        public List<string> Texts { get; } = [];

        public void Received(string text) {
            Texts.Add(text);
        }

        public void Listening() {
        }
    }

    private sealed record PreviewedCommand : ICommand, IPreviewableRequest {
        public bool Preview { get; init; }

        public string? PreviewFingerprint { get; init; }
    }

    private sealed record PreviewedOutcome : IPreviewOutcome<PreviewedOutcome> {
        public string? PreviewFingerprint { get; init; }

        public PreviewedOutcome WithPreviewFingerprint(string? fingerprint) {
            return this with { PreviewFingerprint = fingerprint };
        }
    }

    private sealed class Handler<TRequest, TValue>(Func<Task> body, TValue value) : IHandler<TRequest, Result<TValue>> {
        public int Calls { get; private set; }

        public async ValueTask<Result<TValue>> HandleAsync(TRequest request, CancellationToken ct) {
            Calls++;
            await body();
            return Result<TValue>.Success(value);
        }
    }
}
