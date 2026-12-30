using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A call in a tenant that writes for no tenant, on one database: a job of the application's own store, or a schedule. What
/// the caller has not saved yet stays the caller's (ADR-0294).
/// </summary>
public abstract class JobOfNoTenantTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Schedule = "test.scheduled";
    private static readonly Guid Acme = Guid.CreateVersion7();

    public static TheoryData<string> Calls => ["plain", "kept", "merged", "once", "pause", "resume", "run"];

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task InAUnitOfWork_TheCallersUnsavedRow_IsWrittenInItsTenant_AndCommitsWithTheCall(string call) {
        var host = await NotesHostAsync();
        await using (var scope = host.CreateScope()) {
            using var acme = scope.Get<ITenantContext>().Scope(Acme.ToString());
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            scope.Get<TenantDbContext>().Notes.Add(new Note { Name = "unsaved" });
            await CallAsync(scope, call);
            await unitOfWork.CommitAsync(Ct);
        }

        (await NotesAsync(host)).Should().Equal(Acme);
        await WroteForNoTenantAsync(host, call);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task InAUnitOfWorkThatRollsBack_NeitherTheRowNorTheCallStays(string call) {
        var host = await NotesHostAsync();
        await using (var scope = host.CreateScope()) {
            using var acme = scope.Get<ITenantContext>().Scope(Acme.ToString());
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            scope.Get<TenantDbContext>().Notes.Add(new Note { Name = "unsaved" });
            await CallAsync(scope, call);
        }

        (await NotesAsync(host)).Should().BeEmpty();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(0);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_schedules")).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task InAUnitOfWork_AnUnsavedRowOfAnotherTenant_IsRefused_AndNothingIsWritten(string call) {
        var host = await NotesHostAsync();
        await using (var scope = host.CreateScope()) {
            using var acme = scope.Get<ITenantContext>().Scope(Acme.ToString());
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            scope.Get<TenantDbContext>().Notes.Add(new Note { Name = "unsaved", TenantId = Guid.CreateVersion7() });
            var refused = () => CallAsync(scope, call);
            await refused.Should().ThrowAsync<TenantScopeViolationException>();
        }

        (await NotesAsync(host)).Should().BeEmpty();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs")).Should().Be(0);
    }

    // The call commits on its own, and the row is the caller's to save.
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task WithoutAUnitOfWork_TheCallersUnsavedRow_StaysUnsaved_AndIsStampedWhenTheCallerSaves(string call) {
        var host = await NotesHostAsync();
        await using var scope = host.CreateScope();
        using var acme = scope.Get<ITenantContext>().Scope(Acme.ToString());
        var context = scope.Get<TenantDbContext>();
        context.Notes.Add(new Note { Name = "unsaved" });

        await CallAsync(scope, call);

        (await NotesAsync(host)).Should().BeEmpty();
        await WroteForNoTenantAsync(host, call);
        await context.SaveChangesAsync(Ct);
        (await NotesAsync(host)).Should().Equal(Acme);
    }

    private static async Task CallAsync(StoreTestScope scope, string call) {
        var (jobs, schedules) = (scope.Get<IJobs>(), scope.Get<ISchedules>());
        switch (call) {
            case "plain":
                await jobs.EnqueueAsync(new AcrossJob(Tag()), Ct);
                break;
            case "kept":
                await jobs.EnqueueAsync(new AcrossKeepJob(Tag(), Tag()), Ct);
                break;
            case "merged":
                await jobs.EnqueueAsync(new AcrossMergeJob(Tag(), Tag()), Ct);
                break;
            case "once":
                await jobs.EnqueueAsync(new AcrossJob(Tag()), new JobOptions { OnceKey = Tag() }, Ct);
                break;
            case "pause":
                (await schedules.PauseAsync(Schedule, "note", Ct)).Should().BeTrue();
                break;
            case "resume":
                (await schedules.ResumeAsync(Schedule, Ct)).Should().BeTrue();
                break;
            default:
                (await schedules.RunNowAsync(Schedule, Ct)).Should().NotBeNull();
                break;
        }
    }

    private static async Task WroteForNoTenantAsync(JobTestHost host, string call) {
        if (call is "pause" or "resume") {
            (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_schedules WHERE name = {Schedule}")).Should().Be(1);
            return;
        }

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE tenant_id IS NULL")).Should().Be(1);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages WHERE tenant_id IS NULL")).Should().Be(1);
    }

    // The tenant of every note, whoever's it is.
    private static async Task<Guid[]> NotesAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        using var system = scope.Get<ITenantContext>().SystemScope();
        return await scope.Get<TenantDbContext>().Notes.Select(static note => note.TenantId).ToArrayAsync(Ct);
    }

    private async Task<JobTestHost> NotesHostAsync() {
        var isPostgreSql = IsPostgreSql;
        var host = await HostAsync(configure: services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            services.AddElarionDbContext<TenantDbContext>((options, connection) => {
                if (isPostgreSql) options.UseNpgsql(connection);
                else options.UseSqlite(connection);
            });
            services.AddElarionTenantScopingEntityFrameworkCore<TenantDbContext>();
            TestJobs.AddAcross(services);
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, Schedule,
                new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() });
        });
        await host.ExecuteAsync(isPostgreSql
            ? $"CREATE TABLE notes (\"Id\" uuid PRIMARY KEY, tenant_id uuid NOT NULL, name text NOT NULL)"
            : (Elarion.Sql.SqlInterpolatedStringHandler)$"CREATE TABLE notes (\"Id\" TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, name TEXT NOT NULL)");
        return host;
    }
}

/// <summary>Jobs of no tenant on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobOfNoTenantTests(PostgreSqlJobStoreFixture fixture)
    : JobOfNoTenantTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Jobs of no tenant on SQLite.</summary>
public sealed class SqliteJobOfNoTenantTests(SqliteJobStoreFixture fixture)
    : JobOfNoTenantTests(fixture), IClassFixture<SqliteJobStoreFixture>;
