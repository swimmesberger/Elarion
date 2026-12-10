using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Auditing.EntityFrameworkCore;
using Elarion.Auditing.PostgreSql;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Auditing;

/// <summary>
/// An EF Core host: the audit trail on the SQL session plus change capture for an application context enlisted in it
/// (<c>AddElarionAuditChangeCapture</c>), on a database whose audit table the trail's stream created.
/// </summary>
public sealed class AuditChangeCaptureFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlAuditing();
        services.AddElarionDbContext<AuditIntegrationDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddElarionAuditChangeCapture<AuditIntegrationDbContext>();
    }

    /// <summary>The EF Core host, with the application's <c>properties</c> table.</summary>
    public async Task<StoreTestHost> GetCaptureHostAsync() {
        var host = await GetHostAsync(StoreHost.EntityFrameworkCore);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            AuditIntegrationDbContext.CreateTable.Replace("CREATE TABLE", "CREATE TABLE IF NOT EXISTS"), connection);
        await command.ExecuteNonQueryAsync();
        return host;
    }
}

/// <summary>
/// Change capture for <c>[Audited]</c> EF Core entities (ADR-0045) feeding the trail on the SQL session (ADR-0145): the
/// trail asks the session's participants to flush before it builds the record, so the changes a handler left for the
/// commit are captured too; <c>[AuditIgnore]</c> keeps a column out; a failure's detached record carries the attempted
/// change although its write rolled back.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EfCoreAuditChangeCaptureTests(AuditChangeCaptureFixture fixture)
    : IClassFixture<AuditChangeCaptureFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ChangesLeftForTheCommit_AreCaptured_AndCommitWithTheRecord() {
        var host = await fixture.GetCaptureHostAsync();
        var id = Guid.CreateVersion7();
        await SeedAsync(host, new AuditedProperty { Id = id, Name = "Estate", Street = "Old Street", Secret = "s3cret" });

        await using var scope = host.CreateScope();
        var result = await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            var db = scope.Get<AuditIntegrationDbContext>();
            var property = await db.Properties.SingleAsync(p => p.Id == id, ct);
            // No SaveChanges: the handler leaves its change for the commit.
            property.Street = "New Street";
            property.Secret = "changed-secret";
            audit.SetResource("property", id.ToString());
            return Result<string>.Success("ok");
        }, Ct);

        result.IsSuccess.Should().BeTrue();
        await using (var verify = host.CreateScope()) {
            (await verify.Get<AuditIntegrationDbContext>().Properties.SingleAsync(p => p.Id == id, Ct)).Street
                .Should().Be("New Street");
        }

        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, id.ToString(), Ct)).Should().ContainSingle()
            .Subject;
        line.Outcome.Should().Be(nameof(AuditOutcome.Succeeded));
        line.Changes.Should().Contain("\"property\":\"Street\"");
        line.Changes.Should().Contain("\"oldValue\":\"Old Street\"");
        line.Changes.Should().Contain("\"newValue\":\"New Street\"");
        // [AuditIgnore] keeps the sensitive column out of capture even though it changed.
        line.Changes.Should().NotContain("Secret");
        line.Changes.Should().NotContain("s3cret");
    }

    [Fact]
    public async Task FailedCommand_RollsBackTheFlushedWrite_ButTheDetachedRecordCarriesTheAttemptedChange() {
        var host = await fixture.GetCaptureHostAsync();
        var id = Guid.CreateVersion7();
        await SeedAsync(host, new AuditedProperty { Id = id, Name = "Estate", Street = "Old Street", Secret = "" });

        await using var scope = host.CreateScope();
        var result = await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            var db = scope.Get<AuditIntegrationDbContext>();
            var property = await db.Properties.SingleAsync(p => p.Id == id, ct);
            property.Street = "Attempted Street";
            // A mid-handler flush inside the transaction — the capture point the interceptor exists for.
            await db.SaveChangesAsync(ct);
            audit.SetResource("property", id.ToString());
            return Result<string>.Failure(AppError.BusinessRule("nope"));
        }, Ct);

        result.IsSuccess.Should().BeFalse();
        await using (var verify = host.CreateScope()) {
            (await verify.Get<AuditIntegrationDbContext>().Properties.SingleAsync(p => p.Id == id, Ct)).Street
                .Should().Be("Old Street");
        }

        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, id.ToString(), Ct)).Should().ContainSingle()
            .Subject;
        line.Outcome.Should().Be(nameof(AuditOutcome.Failed));
        line.ErrorKind.Should().Be(nameof(ErrorKind.BusinessRule));
        line.Changes.Should().Contain("\"newValue\":\"Attempted Street\"");
    }

    [Fact]
    public async Task AddedEntity_RecordsTheCreation_WithTheFinalKey() {
        var host = await fixture.GetCaptureHostAsync();
        var id = Guid.CreateVersion7();

        await using var scope = host.CreateScope();
        var result = await AuditPipeline.RunAsync(scope.Services, (audit, _) => {
            scope.Get<AuditIntegrationDbContext>().Properties
                .Add(new AuditedProperty { Id = id, Name = "New", Street = "Street 1", Secret = "" });
            audit.SetResource("property", id.ToString());
            return Task.FromResult(Result<string>.Success("ok"));
        }, Ct);

        result.IsSuccess.Should().BeTrue();
        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, id.ToString(), Ct)).Should().ContainSingle()
            .Subject;
        line.Outcome.Should().Be(nameof(AuditOutcome.Succeeded));
        line.Changes.Should().Contain($"\"entityId\":\"{id}\"");
        line.Changes.Should().Contain("\"entity\":\"AuditedProperty\"");
    }

    [Fact]
    public void Registration_AttachesTheInterceptor_AndTheDefaultContributorOnce() {
        var services = new ServiceCollection();
        services.AddElarionAuditChangeCapture<AuditIntegrationDbContext>();
        services.AddElarionAuditChangeCapture<AuditIntegrationDbContext>();

        services.Where(descriptor => descriptor.ServiceType == typeof(IAuditChangeContributor)).Should()
            .ContainSingle();
        services.Where(descriptor => descriptor.ServiceType == typeof(AuditSaveChangesInterceptor)).Should()
            .ContainSingle();
        // Capture alone stores nothing: the trail is a registration of its own.
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IAuditTrail));
    }

    private static async Task SeedAsync(StoreTestHost host, AuditedProperty property) {
        await using var scope = host.CreateScope();
        var db = scope.Get<AuditIntegrationDbContext>();
        db.Properties.Add(property);
        await db.SaveChangesAsync(Ct);
    }
}
