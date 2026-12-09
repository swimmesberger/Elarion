using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0042: creates the tables of the tenant-scoped records once.</summary>
public sealed class PostgreSqlTenantRowsFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            _dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            await using var command = _dataSource.CreateCommand(SqlTenantRowsTests.Schema);
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>
/// Spec 0042 on PostgreSQL: the shared scenarios, and the statements only PostgreSQL sends: COPY and the many-row update
/// over arrays.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantRowsTests(PostgreSqlTenantRowsFixture fixture)
    : SqlTenantRowsTests, IClassFixture<PostgreSqlTenantRowsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession(ITenantContext? tenant) {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource), tenant: tenant);
    }

    [Fact]
    public async Task CopyIn_StampsTheTenant_AndRefusesARowOfAnother() {
        SkipUnlessAvailable();
        var rows = Enumerable.Range(0, 3)
            .Select(i => new TenantProject { Id = Guid.CreateVersion7(), Name = "copy" + i })
            .ToArray();
        await using (var a = As(TenantA)) (await a.CopyInAsync(rows, Ct)).Should().Be(3);

        await using (var check = As(TenantA))
            (await check.FindManyAsync(TenantProject.ByKeys(rows.Select(static r => r.Id)), Ct))
                .Should().HaveCount(3).And.OnlyContain(r => r.TenantId == Guid.Parse(TenantA));

        var foreign = new TenantProject { Id = Guid.CreateVersion7(), Name = "foreign", TenantId = Guid.Parse(TenantB) };
        await using var b = As(TenantA);
        var copy = async () => await b.CopyInAsync([foreign], Ct);
        await copy.Should().ThrowAsync<TenantScopeViolationException>();
    }

    [Fact]
    public async Task UpdateMany_ChangesOnlyTheTenantsRows_AndRefusesARowOfAnother() {
        SkipUnlessAvailable();
        TenantProject project;
        TenantTask[] tasks;
        await using (var a = As(TenantA)) {
            project = await a.InsertAsync(new TenantProject { Id = Guid.CreateVersion7(), Name = "many" }, Ct);
            tasks = [
                await a.InsertAsync(new TenantTask { Id = Guid.CreateVersion7(), ProjectId = project.Id, Title = "1" }, Ct),
                await a.InsertAsync(new TenantTask { Id = Guid.CreateVersion7(), ProjectId = project.Id, Title = "2" }, Ct)
            ];
            var updated = await a.UpdateManyAsync(tasks.Select(static t => t with { Title = t.Title + "!" }), Ct);
            updated.IsSuccess.Should().BeTrue();
            updated.Value!.Select(static t => t.Title).Should().BeEquivalentTo("1!", "2!");
        }

        await using var b = As(TenantB);
        var foreign = async () => await b.UpdateManyAsync(tasks.Select(static t => t with { Title = "b" }), Ct);
        await foreign.Should().ThrowAsync<TenantScopeViolationException>();
        // A's keys under B's tenant: the predicate matches none of them.
        var asB = await b.UpdateManyAsync(
            tasks.Select(t => t with { Title = "b", TenantId = Guid.Parse(TenantB), Version = t.Version + 1 }), Ct);
        asB.IsSuccess.Should().BeFalse();
    }
}
