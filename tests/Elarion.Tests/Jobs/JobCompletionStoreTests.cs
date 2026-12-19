using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Tests.Infrastructure;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A job's end in its own transaction, on a real database (spec 0068, FR-021, FR-022; ADR-0221): under read committed,
/// repeatable read and serializable, with the business rows written through the SQL session or an EF Core context on
/// it, the job's work and its end commit together or not at all; a job without a transaction gets its end from the
/// worker.
/// </summary>
public abstract class JobCompletionStoreTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    public static TheoryData<StoreHost, string> Levels() {
        var data = new TheoryData<StoreHost, string>();
        foreach (var kind in new[] { StoreHost.Sql, StoreHost.EntityFrameworkCore })
            foreach (var level in new[] { "read-committed", "repeatable-read", "serializable" })
                data.Add(kind, level);
        return data;
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public async Task Spec0068_FR021_ASucceedingJobsWork_AndItsEnd_CommitTogether(StoreHost kind, string level) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();

        var job = await EnqueueAsync(host, level, tag);

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(1);
        done.EndedAt.Should().NotBeNull();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        Script.CallsOf(tag).Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(Levels))]
    public async Task Spec0068_FR021_AFailingJobsWork_RollsBack_AndOnlyItsFailureIsWritten(StoreHost kind, string level) {
        var host = await RunningHostAsync(kind);
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            return Result.Failure(AppError.BusinessRule("Refused.", "test.refused"));
        });

        var job = await EnqueueAsync(host, level, tag);

        var failed = await host.WaitForStateAsync(job.Id, JobState.Failed);
        failed.LastError!.Code.Should().Be("test.refused");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR022_ANoTransactionJob_GetsItsEndFromTheWorker() {
        var host = await RunningHostAsync();
        var tag = Tag();

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        var done = await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        done.Attempts.Should().Be(1);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    // The job of the level, enqueued as its own command type, which is what the catalog finds its job by.
    private static Task<EnqueuedJob> EnqueueAsync(JobTestHost host, string level, string tag) {
        return level switch {
            "read-committed" => host.EnqueueAsync(new ReadCommittedJob(tag)),
            "repeatable-read" => host.EnqueueAsync(new RepeatableReadJob(tag)),
            _ => host.EnqueueAsync(new SerializableJob(tag))
        };
    }
}

/// <summary>Completion on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobCompletionStoreTests(PostgreSqlJobStoreFixture fixture)
    : JobCompletionStoreTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Completion on SQLite.</summary>
public sealed class SqliteJobCompletionStoreTests(SqliteJobStoreFixture fixture)
    : JobCompletionStoreTests(fixture), IClassFixture<SqliteJobStoreFixture>;
