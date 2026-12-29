using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Auditing.PostgreSql;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Auditing;

/// <summary>
/// The durable audit trail written once against the SQL session (ADR-0045, ADR-0145), run in an EF Core host and in an
/// EF-free host, composed the way the generated pipeline composes it. A success record commits or rolls back with the
/// handler's business write; a failure's detached record survives the rollback; the scope counts as recorded only once
/// the transaction committed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAuditTrailTests(AuditTrailFixture fixture) : IClassFixture<AuditTrailFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SuccessfulCommand_CommitsTheRecordWithTheBusinessWrite(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        var result = await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            await scope.WriteBusinessRowAsync(resourceId, ct);
            audit.SetResource("property", resourceId);
            audit.AddDetail("reason", "move");
            return Result<string>.Success("ok");
        }, Ct);

        result.IsSuccess.Should().BeTrue();
        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(1);
        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Subject;
        line.Action.Should().Be(AuditPipeline.Action);
        line.Outcome.Should().Be(nameof(AuditOutcome.Succeeded));
        line.ResourceType.Should().Be("property");
        line.ErrorKind.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task FailedCommand_RollsBackTheBusinessWrite_ButTheDetachedFailureRecordSurvives(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        var result = await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            await scope.WriteBusinessRowAsync(resourceId, ct);
            audit.SetResource("property", resourceId);
            return Result<string>.Failure(AppError.BusinessRule("nope"));
        }, Ct);

        result.IsSuccess.Should().BeFalse();
        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(0);
        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Subject;
        line.Outcome.Should().Be(nameof(AuditOutcome.Failed));
        line.ErrorKind.Should().Be(nameof(ErrorKind.BusinessRule));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CommitPhaseFailure_RollsBackTheSuccessRecord_AndWritesTheDetachedFailedRecord(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        // The COMMIT itself fails: the success record rolls back with the business write, and the scope must not
        // count as recorded — the outer decorator writes the detached Failed record instead of leaving no trace.
        await using var scope = host.CreateScope();
        var act = async () => await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            await scope.WriteBusinessRowAsync(resourceId, ct);
            audit.SetResource("property", resourceId);
            return Result<string>.Success("ok");
        }, Ct, failCommit: true);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("commit lost");
        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(0);
        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Subject;
        line.Outcome.Should().Be(nameof(AuditOutcome.Failed));
        line.ErrorKind.Should().Be(nameof(ErrorKind.Internal));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PostCommitDecoratorFailure_KeepsTheDurableSuccessRecord_WithoutASpuriousDetachedRecord(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        // A decorator between the outer audit decorator and the transaction throws after the commit: the session told
        // the trail the transaction committed, so exactly one Succeeded record exists.
        await using var scope = host.CreateScope();
        var act = async () => await AuditPipeline.RunAsync(scope.Services, async (audit, ct) => {
            await scope.WriteBusinessRowAsync(resourceId, ct);
            audit.SetResource("property", resourceId);
            return Result<string>.Success("ok");
        }, Ct, wrapTransaction: static inner => new ThrowAfterCommitDecorator(inner));

        await act.Should().ThrowAsync<TimeoutException>();
        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(1);
        (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Which.Outcome.Should().Be(nameof(AuditOutcome.Succeeded));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task OutsideATransaction_TheRecordIsDurableAtOnce(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        var durability = await scope.Get<IAuditTrail>().RecordAsync(() => new AuditRecord {
            Id = Guid.CreateVersion7(), OccurredAt = DateTimeOffset.UtcNow, Action = "properties.read",
            ResourceType = "property", ResourceId = resourceId, Outcome = AuditOutcome.Succeeded,
            Changes = [new AuditChange { Entity = "AuditedProperty", EntityId = resourceId, Property = "Street",
                OldValue = "a", NewValue = "b", Kind = AuditChangeKind.Modified }]
        }, Ct);

        durability.Should().Be(AuditRecordDurability.Durable);
        scope.Session.CurrentTransaction.Should().BeNull();
        var line = (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Subject;
        line.Action.Should().Be("properties.read");
        line.Changes.Should().Contain("\"property\":\"Street\"").And.Contain("\"newValue\":\"b\"");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AChangeAddedWhileAParticipantWritesBack_IsInTheRecord(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = Guid.NewGuid().ToString("N");

        // What an application's own SaveChanges interceptor does for a write the handler left to the commit.
        await using var scope = host.CreateScope();
        scope.Get<ISqlSessionEnlistment>().Enlist(new RecordingParticipant(scope.Get<IAuditScope>(), resourceId));
        var result = await AuditPipeline.RunAsync(scope.Services, (audit, _) => {
            audit.SetResource("property", resourceId);
            return Task.FromResult(Result<string>.Success("ok"));
        }, Ct);

        result.IsSuccess.Should().BeTrue();
        (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Should().ContainSingle()
            .Which.Changes.Should().Contain("\"newValue\":\"New Street\"");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task RetentionPurge_DeletesRecordsOlderThanTheWindow_AndKeepsTheRest(StoreHost kind) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await fixture.CreateHostAsync(kind, services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddElarionPostgreSqlAuditing(options => options.RetainFor = TimeSpan.FromDays(30));
        });
        var resourceId = Guid.NewGuid().ToString("N");
        await using (var scope = host.CreateScope()) {
            var trail = scope.Get<IAuditTrail>();
            foreach (var age in new[] { 40, 31, 29, 1 })
                await trail.RecordDetachedAsync(new AuditRecord {
                    Id = Guid.CreateVersion7(), OccurredAt = clock.GetUtcNow().AddDays(-age),
                    Action = $"aged.{age}", ResourceId = resourceId, Outcome = AuditOutcome.Succeeded
                }, Ct);
        }

        var service = host.Services.GetServices<IHostedService>().OfType<AuditRetentionService>().Single();
        (await service.PurgeAsync(TimeSpan.FromDays(30), Ct)).Should().Be(2);

        (await AuditPipeline.ReadAsync(host.ConnectionString, resourceId, Ct)).Select(line => line.Action)
            .Should().Equal("aged.29", "aged.1");
    }

    [Fact]
    public void Registration_ReplacesNoTrail_AndRunsNoPurgeWorkerUnlessRetentionIsSet() {
        var services = new ServiceCollection();
        services.AddElarionPostgreSqlAuditing();
        services.AddElarionPostgreSqlAuditing();

        services.Where(descriptor => descriptor.ServiceType == typeof(IAuditTrail)).Should().ContainSingle()
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IHostedService));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IAuditScope));

        var retained = new ServiceCollection();
        retained.AddElarionPostgreSqlAuditing(options => options.RetainFor = TimeSpan.FromDays(90));
        retained.AddElarionPostgreSqlAuditing(options => options.RetainFor = TimeSpan.FromDays(90));
        retained.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)).Should().ContainSingle()
            .Which.ImplementationType.Should().Be<AuditRetentionService>();
    }

    [Fact]
    public void Spec0155_FR009_TheHostsRetentionHolds_AfterTheDefaultAsBefore() {
        var services = new ServiceCollection();
        services.AddElarionPostgreSqlAuditing();
        services.AddElarionPostgreSqlAuditing(options => options.RetainFor = TimeSpan.FromDays(90));
        services.AddElarionPostgreSqlAuditing();

        services.Where(descriptor => descriptor.ServiceType == typeof(AuditRetentionOptions)).Should().ContainSingle()
            .Which.ImplementationInstance.Should().BeOfType<AuditRetentionOptions>()
            .Which.RetainFor.Should().Be(TimeSpan.FromDays(90));
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IHostedService));
    }

    private sealed class RecordingParticipant(IAuditScope audit, string entityId) : ISqlSessionParticipant {
        private bool _written;

        public void Join(System.Data.Common.DbTransaction transaction) {
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) {
            if (_written) return ValueTask.CompletedTask;
            _written = true;
            audit.AddChange(new AuditChange {
                Entity = "Property", EntityId = entityId, Property = "Street", OldValue = "Old Street",
                NewValue = "New Street", Kind = AuditChangeKind.Modified
            });
            return ValueTask.CompletedTask;
        }

        public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }

        public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The enlistment's flush, which the audit trail calls before it builds the record.</summary>
public sealed class SqlSessionFlushTests {
    [Fact]
    public async Task Flush_AsksEveryParticipantToWriteBack_WithoutEndingTheirPart() {
        // Registering the database opens nothing; neither enlisting outside a transaction nor flushing needs a
        // connection.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=unused");
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var enlistment = scope.ServiceProvider.GetRequiredService<ISqlSessionEnlistment>();
        var first = new CountingParticipant();
        var second = new CountingParticipant();
        enlistment.Enlist(first);
        enlistment.Enlist(second);

        await enlistment.FlushAsync(TestContext.Current.CancellationToken);

        first.Flushes.Should().Be(1);
        second.Flushes.Should().Be(1);
        first.Left.Should().BeFalse();
    }

    private sealed class CountingParticipant : ISqlSessionParticipant {
        public int Flushes { get; private set; }

        public bool Left { get; private set; }

        public void Join(System.Data.Common.DbTransaction transaction) {
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) {
            Flushes++;
            return ValueTask.CompletedTask;
        }

        public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
            Left = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }
    }
}
