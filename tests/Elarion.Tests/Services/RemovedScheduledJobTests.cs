using AwesomeAssertions;
using Elarion.Abstractions.Scheduling;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// Spec 0069, FR-032: the in-memory scheduler is gone, and <c>[ScheduledJob]</c> with it. No type stays behind to name
/// the replacements in the build: the changelog names what went and what to write instead, and the published pages show
/// only the new form.
/// </summary>
public sealed class RemovedScheduledJobTests {
    [Fact]
    public void Spec0069_FR032_TheSchedulersTypes_AreGone() {
        var abstractions = typeof(NodeTimerAttribute).Assembly;
        var core = typeof(Elarion.Scheduling.Durations).Assembly;

        foreach (var name in new[] {
                     "Elarion.Abstractions.Scheduling.ScheduledJobAttribute",
                     "Elarion.Abstractions.Scheduling.IJobScheduler",
                     "Elarion.Abstractions.Scheduling.IJobSchedulerInspector",
                     "Elarion.Abstractions.Scheduling.IScheduledJobContext",
                     "Elarion.Abstractions.Scheduling.IScheduledOccurrenceCoordinator",
                     "Elarion.Abstractions.Scheduling.ScheduledJobDescriptor",
                     "Elarion.Abstractions.Scheduling.ScheduledJobSchedule",
                     "Elarion.Abstractions.Scheduling.SchedulerTelemetry"
                 })
            abstractions.GetType(name).Should().BeNull(name);
        core.GetType("Elarion.Scheduling.InMemoryScheduler").Should().BeNull();
    }
}
