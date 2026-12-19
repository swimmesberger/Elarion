using System.ComponentModel;
using AwesomeAssertions;
using Elarion.Abstractions.Scheduling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// Spec 0069, FR-032: the in-memory scheduler is gone, and an application that still marks a method
/// <c>[ScheduledJob]</c> fails the build with one error that names both replacements, as replaced hosting calls do
/// (ADR-0152).
/// </summary>
public sealed class RemovedScheduledJobTests {
    [Theory]
    [InlineData("""[ScheduledJob("billing.nightly", Cron = "0 0 3 * * *", TimeZone = "Europe/Vienna")]""")]
    [InlineData("""[ScheduledJob("mailbox.poll", FixedDelay = "${Mailbox:PollingInterval:-15m}", Enabled = "${Mailbox:Enabled:-false}")]""")]
    [InlineData("""[ScheduledJob("cache.warm", FixedRate = "5m", InitialDelay = "30s", RunOnStart = false, Group = "cache", MaxConcurrentRuns = 1)]""")]
    public void Spec0069_FR032_AScheduledJob_FailsTheBuild_NamingJobWithScheduleAndNodeTimer(string attribute) {
        var errors = Compile(attribute);

        var error = errors.Should().ContainSingle("the obsolete error is the only one").Which;
        error.Id.Should().Be("CS0619");
        error.GetMessage().Should().Contain("[Job] and [Schedule]").And.Contain("[NodeTimer]")
            .And.Contain("https://elarion.wimmesberger.dev/docs/concepts/background-work");
    }

    [Fact]
    public void Spec0069_FR032_TheRemovedAttribute_IsAnErrorAndHiddenFromCompletion() {
        // Named by text: a typeof would itself fail this build.
        var type = typeof(NodeTimerAttribute).Assembly.GetType("Elarion.Abstractions.Scheduling.ScheduledJobAttribute")!;

        type.GetCustomAttributes(typeof(ObsoleteAttribute), false).Cast<ObsoleteAttribute>()
            .Should().ContainSingle().Which.IsError.Should().BeTrue();
        type.GetCustomAttributes(typeof(EditorBrowsableAttribute), false).Cast<EditorBrowsableAttribute>()
            .Should().ContainSingle().Which.State.Should().Be(EditorBrowsableState.Never);
    }

    [Fact]
    public void Spec0069_FR032_TheSchedulersTypes_AreGone() {
        var abstractions = typeof(NodeTimerAttribute).Assembly;
        var core = typeof(Elarion.Scheduling.Durations).Assembly;

        foreach (var name in new[] {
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

    private static IReadOnlyList<Diagnostic> Compile(string attribute) {
        var source =
            $$"""
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions.Scheduling;

              public sealed class Work
              {
                  {{attribute}}
                  public Task RunAsync(CancellationToken ct) => Task.CompletedTask;
              }
              """;
        var compilation = CSharpCompilation.Create(
            "RemovedScheduledJob",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(SharedMetadataReferences.FromFile),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
    }
}
