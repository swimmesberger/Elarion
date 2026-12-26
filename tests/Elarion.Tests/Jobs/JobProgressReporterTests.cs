using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The throttle of a run's progress reports (spec 0082, FR-022), on a clock the test moves: one write per interval
/// however often the handler reports, the latest report written by the timer or handed to the end of the attempt, and a
/// write the store could not make tried again an interval later, never at every report.
/// </summary>
public sealed class JobProgressReporterTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0082_FR028_AReportsTime_IsWhatPostgreSqlKeeps_SoTheEventAndTheStoredReportAgree() {
        // A clock on Linux counts in ticks of 100 ns, PostgreSQL keeps microseconds.
        var clock = new FakeTimeProvider(Start.AddTicks(755_237));
        using var reporter = new JobProgressReporter(clock, IJobContext.ProgressInterval, new FakeStore().WriteAsync,
            NullLogger.Instance);

        await reporter.ReportAsync(40, "page 4 of 10", Ct);

        reporter.Latest!.ReportedAt.Should().Be(Start.AddTicks(755_230));
    }

    [Fact]
    public async Task Spec0082_FR022_AThousandReports_InOneInterval_WriteOnce_AndTheTimerWritesTheLatest() {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        using var reporter = new JobProgressReporter(clock, IJobContext.ProgressInterval, store.WriteAsync,
            NullLogger.Instance);

        for (var row = 1; row <= 1000; row++) await reporter.ReportAsync(row / 10, $"row {row}", Ct);

        store.Written.Should().Equal(new JobProgressValue(0, "row 1", Start));
        reporter.Unwritten.Should().Be(new JobProgressValue(100, "row 1000", Start));

        clock.Advance(IJobContext.ProgressInterval - TimeSpan.FromMilliseconds(1));
        store.Written.Should().HaveCount(1, "the interval has not passed");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await store.WaitForAsync(2);

        store.Written[1].Should().Be(new JobProgressValue(100, "row 1000", Start));
        reporter.Unwritten.Should().BeNull();
        reporter.Writes.Should().Be(2);
        reporter.Close().Should().BeNull("nothing is left for the end of the attempt");
    }

    [Fact]
    public async Task Spec0082_FR022_TheReportHeldBackWhenTheRunEnds_GoesToTheEnd_AndNoWriteStartsAfterIt() {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        using var reporter = new JobProgressReporter(clock, IJobContext.ProgressInterval, store.WriteAsync,
            NullLogger.Instance);
        await reporter.ReportAsync(10, "first", Ct);
        await reporter.ReportAsync(90, "last", Ct);

        var end = reporter.Close();
        clock.Advance(TimeSpan.FromMinutes(1));
        await reporter.ReportAsync(100, "after the end", Ct);

        end.Should().Be(new JobProgressValue(90, "last", Start));
        store.Written.Should().ContainSingle().Which.Text.Should().Be("first");
        reporter.Writes.Should().Be(1);
    }

    [Fact]
    public async Task Spec0082_FR022_AWriteTheStoreCouldNotMake_IsTriedAgainAnIntervalLater_NotAtEveryReport() {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore { Refuse = true };
        using var reporter = new JobProgressReporter(clock, IJobContext.ProgressInterval, store.WriteAsync,
            NullLogger.Instance);

        for (var row = 1; row <= 100; row++) await reporter.ReportAsync(row, null, Ct);

        reporter.Writes.Should().Be(1, "the one try of the interval found the row held");
        reporter.Unwritten.Should().Be(new JobProgressValue(100, null, Start));
        store.Refuse = false;
        clock.Advance(IJobContext.ProgressInterval);
        await store.WaitForAsync(1);

        store.Written.Should().Equal(new JobProgressValue(100, null, Start));
        reporter.Writes.Should().Be(2);
        reporter.Close().Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR022_AFailedWrite_DoesNotFailTheReport_AndTheReportStaysForTheEnd() {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore { Throw = true };
        using var reporter = new JobProgressReporter(clock, IJobContext.ProgressInterval, store.WriteAsync,
            NullLogger.Instance);

        await reporter.ReportAsync(50, "half", Ct);

        reporter.Close().Should().Be(new JobProgressValue(50, "half", Start));
    }

    private sealed class FakeStore {
        private readonly List<JobProgressValue> _written = [];

        public bool Refuse { get; set; }

        public bool Throw { get; init; }

        public IReadOnlyList<JobProgressValue> Written {
            get {
                lock (_written) return [.. _written];
            }
        }

        public Task<bool> WriteAsync(JobProgressValue value, CancellationToken ct) {
            if (Throw) throw new InvalidOperationException("The database is away.");
            if (Refuse) return Task.FromResult(false);

            lock (_written) _written.Add(value);
            return Task.FromResult(true);
        }

        public async Task WaitForAsync(int count) {
            await Wait.UntilAsync(() => Written.Count >= count, TimeSpan.FromSeconds(10));
        }
    }
}
