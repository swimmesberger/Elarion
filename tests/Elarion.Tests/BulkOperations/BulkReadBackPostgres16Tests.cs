using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// The bulk test model on PostgreSQL 16, the last release without <c>MERGE … RETURNING</c>; Docker-gated like the
/// other bulk fixtures.
/// </summary>
public sealed class BulkPostgres16Fixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:16-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL 16 Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        ConnectionString = _container.GetConnectionString();
        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    public BulkInsertDbContext CreateContext(SessionStateInterceptor? interceptor = null) {
        var options = new DbContextOptionsBuilder<BulkInsertDbContext>().UseNpgsql(ConnectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new BulkInsertDbContext(options.Options);
    }
}

/// <summary>
/// Spec 0090, FR-027 against a real PostgreSQL 16: a read-back insert whose key the database generates is refused
/// before a statement is sent, and one whose key the application assigns, which needs no <c>MERGE</c>, works.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkReadBackPostgres16Tests(BulkPostgres16Fixture fixture) : IClassFixture<BulkPostgres16Fixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR027_OnPostgreSql16_AKeyTheDatabaseGenerates_IsRefusedBeforeAStatementIsSent(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Guid.CreateVersion7().ToString("N");
        var parents = Enumerable.Range(0, 5).Select(i => new BulkParent { Name = $"pg16-{run}-{i}" }).ToList();
        var interceptor = new SessionStateInterceptor();
        await using var context = fixture.CreateContext(interceptor);
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.Parents.ExecuteInsertReadBackAsync(parents, Ct);

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*needs PostgreSQL 17 or later*The server is PostgreSQL 16.*Assign the key in the application*");
        interceptor.Seen.Should().BeEmpty("nothing is sent before the version is checked");
        parents.Should().AllSatisfy(p => p.Id.Should().Be(0));
        var names = parents.Select(p => p.Name).ToList();
        (await context.Parents.AsNoTracking().CountAsync(p => names.Contains(p.Name), Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR027_OnPostgreSql16_AKeyTheApplicationAssigns_IsReadBack(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Guid.CreateVersion7().ToString("N");
        var invoices = Enumerable.Range(0, 5).Select(i => new BulkInvoice {
            Id = Guid.CreateVersion7(), Number = new DeviceCode($"pg16-{run}-{i}"), Quantity = i, UnitPrice = 2m,
            Audit = new InvoiceAudit()
        }).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Invoices.ExecuteInsertReadBackAsync(invoices, Ct)).Should().Be(5);
        (await context.Invoices.ExecuteUpsertReadBackAsync(invoices, u => u.Match(i => i.Number), Ct)).Should().Be(5);

        var ids = invoices.Select(i => i.Id).ToList();
        (await context.Invoices.AsNoTracking().Where(i => ids.Contains(i.Id)).ToListAsync(Ct))
            .Should().BeEquivalentTo(invoices);
    }
}
