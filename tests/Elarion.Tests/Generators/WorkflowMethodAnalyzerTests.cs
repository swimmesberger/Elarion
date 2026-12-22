using System.Collections.Immutable;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// What the build checks in a workflow method (spec 0083, FR-035 to FR-039): a value a replay would not get again is
/// <c>ELWF007</c>, an await of something that is not the run <c>ELWF008</c>, two steps of one name <c>ELWF009</c>, a step
/// of a constant name inside a loop <c>ELWF010</c>, a step name the run refuses <c>ELWF011</c>, a step, wait or delay
/// inside <c>using</c>, <c>try … finally</c> or <c>lock</c> <c>ELWF012</c>, and a step whose request has no handler
/// <c>ELWF013</c>; each at the place it is written.
/// </summary>
public sealed class WorkflowMethodAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.IO;
        using System.Security.Cryptography;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Results;
        using Elarion.Abstractions.Workflows;

        #nullable enable
        namespace Sample.Deploys {
            public sealed record Approval(bool Granted);

            public static class BackUpStack {
                public sealed record Command : ICommand<Command, Archive> { public Guid StackId { get; init; } }
                public sealed record Archive(string Name);
                public sealed class Handler : IHandler<Command, Result<Archive>> {
                    public ValueTask<Result<Archive>> HandleAsync(Command command, CancellationToken ct) =>
                        ValueTask.FromResult(Result<Archive>.Success(new Archive("a")));
                }
            }

            public static class DeployStack {
                public sealed record Command : ICommand<Command, Unit> {
                    public Guid StackId { get; init; }
                    public string Version { get; init; } = "";
                }
                public sealed class Handler : IHandler<Command, Result> {
                    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) => ValueTask.FromResult(Result.Success());
                }
            }

            public static class RestoreStack {
                public sealed record Command : ICommand<Command, Unit> { public string Archive { get; init; } = ""; }
                public sealed class Handler : IHandler<Command, Result> {
                    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) => ValueTask.FromResult(Result.Success());
                }
            }

            // A command that answers nothing: a plain ICommand, handled by an IHandler<T>.
            public static class NotifyOwner {
                public sealed record Command : ICommand { public Guid StackId { get; init; } }
                public sealed class Handler : IHandler<Command> {
                    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) => ValueTask.FromResult(Result.Success());
                }
            }

            // A command no class handles.
            public sealed record Orphan(string Tag) : ICommand<Orphan, Unit>;

            // A plain command no class handles.
            public sealed record PlainOrphan(string Tag) : ICommand;

            public static class Remote {
                public static Task<int> CallAsync() => Task.FromResult(1);
                public static async IAsyncEnumerable<int> ItemsAsync() { await Task.Yield(); yield return 1; }
            }

            public sealed class Resource : IDisposable, IAsyncDisposable {
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            public static class RunSteps {
                // A step helper of the application, as an extension of the run.
                public static ValueTask<Result<BackUpStack.Archive>> BackUpAsync(this IWorkflowRun run, Guid stackId) =>
                    run.StepAsync("backup", new BackUpStack.Command { StackId = stackId });
            }

            public sealed record Input(Guid StackId, string Version, IReadOnlyList<string> Hosts);

        """;

    [Fact]
    public async Task Spec0083_FR035_FR038_TheIntentExample_HasNoDiagnostics() {
        var diagnostics = await AnalyzeAsync(Preamble +
                                             """
                                                 [Workflow("stacks.safeDeploy")]
                                                 public sealed class SafeDeploy : IWorkflow<SafeDeploy.Input> {
                                                     public static readonly Signal<Approval> Approval = new("approval");
                                                     public sealed record Input(Guid StackId, string Version);

                                                     public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
                                                         var backup = await run.StepAsync("backup", new BackUpStack.Command { StackId = input.StackId });
                                                         if (!backup.IsSuccess) return backup.Error;

                                                         var approval = await run.WaitAsync(Approval, timeout: TimeSpan.FromDays(3));
                                                         if (approval is not { Granted: true }) return AppError.BusinessRule("The deployment was not approved.");

                                                         var deploy = await run.StepAsync("deploy", new DeployStack.Command { StackId = input.StackId, Version = input.Version },
                                                             undo: _ => new RestoreStack.Command { Archive = backup.Value.Name });
                                                         return deploy.IsSuccess ? Result.Success() : deploy.Error;
                                                     }
                                                 }
                                             }
                                             """);

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("var now = DateTime.UtcNow;", "DateTime.UtcNow", "reads the clock (DateTime.UtcNow)")]
    [InlineData("var now = DateTime.Now;", "DateTime.Now", "reads the clock (DateTime.Now)")]
    [InlineData("var today = DateTime.Today;", "DateTime.Today", "reads the clock (DateTime.Today)")]
    [InlineData("var now = DateTimeOffset.UtcNow;", "DateTimeOffset.UtcNow", "reads the clock (DateTimeOffset.UtcNow)")]
    [InlineData("var now = TimeProvider.System.GetUtcNow();", "TimeProvider.System.GetUtcNow()", "reads the clock (TimeProvider.GetUtcNow)")]
    [InlineData("var watch = Stopwatch.StartNew();", "Stopwatch.StartNew()", "reads the clock (Stopwatch.StartNew)")]
    [InlineData("var ticks = Environment.TickCount64;", "Environment.TickCount64", "reads the clock (Environment.TickCount64)")]
    [InlineData("var id = Guid.NewGuid();", "Guid.NewGuid()", "makes a new Guid (Guid.NewGuid)")]
    [InlineData("var id = Guid.CreateVersion7();", "Guid.CreateVersion7()", "makes a new Guid (Guid.CreateVersion7)")]
    [InlineData("var n = Random.Shared.Next();", "Random.Shared", "draws a random number (Random.Shared)")]
    [InlineData("var n = new Random().Next();", "new Random()", "draws a random number (new Random())")]
    [InlineData("var n = RandomNumberGenerator.GetInt32(10);", "RandomNumberGenerator.GetInt32(10)", "draws a random number (RandomNumberGenerator.GetInt32)")]
    public async Task Spec0083_FR035_AValueAReplayWouldNotGetAgain_IsReported_WhereItIsRead(string statement, string at, string what) {
        var diagnostic = (await AnalyzeAsync(Workflow(statement + "\nawait run.StepAsync(\"backup\", new BackUpStack.Command());")))
            .Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF007");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        Text(diagnostic).Should().Be(at);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Deploys.Subject").And.Contain(what);
    }

    [Fact]
    public async Task Spec0083_FR035_AClock_InALocalFunction_AHelperOfTheWorkflow_OrAnUndo_IsReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            DateTimeOffset Later() => DateTimeOffset.UtcNow.AddDays(1);
            await run.DelayUntilAsync(Later());
            await run.DelayUntilAsync(Tomorrow());
            await run.StepAsync("deploy", new DeployStack.Command(), undo: _ => new RestoreStack.Command { Archive = Guid.NewGuid().ToString() });
            """,
            "private static DateTimeOffset Tomorrow() => DateTime.UtcNow.AddDays(1);\n"
            + "private static DateTimeOffset NeverCalled() => DateTime.UtcNow;"));

        diagnostics.Select(static d => (d.Id, Text(d))).Should().BeEquivalentTo([
            ("ELWF007", "DateTimeOffset.UtcNow"), ("ELWF007", "DateTime.UtcNow"), ("ELWF007", "Guid.NewGuid()")
        ]);
    }

    [Fact]
    public async Task Spec0083_FR035_RunStartedAt_ASeededRandom_AndValuesOfTheInput_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            var tomorrow = run.StartedAt.Date.AddDays(1).AddHours(8);
            var pick = new Random(input.Version.Length).Next(input.Hosts.Count);
            var id = Guid.Parse("0190d6c4-0000-7000-8000-000000000000");
            await run.DelayUntilAsync(tomorrow);
            await run.StepAsync("backup", new BackUpStack.Command { StackId = input.StackId });
            """));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("await Task.Delay(1000);", "await Task.Delay(1000)", "'Task.Delay'", "run.DelayAsync")]
    [InlineData("await Remote.CallAsync();", "await Remote.CallAsync()", "'Remote.CallAsync'", "Send the work as a step")]
    [InlineData("await Remote.CallAsync().ConfigureAwait(false);", "await Remote.CallAsync().ConfigureAwait(false)", "'Remote.CallAsync'", "Send the work as a step")]
    [InlineData("var pending = run.StepAsync(\"backup\", new BackUpStack.Command()); await pending;", "await pending", "the task kept in 'pending'", "where it is made")]
    [InlineData("await Task.WhenAll(run.StepAsync(\"backup\", new BackUpStack.Command()).AsTask(), run.StepAsync(\"deploy\", new DeployStack.Command()).AsTask());",
        "await Task.WhenAll(run.StepAsync(\"backup\", new BackUpStack.Command()).AsTask(), run.StepAsync(\"deploy\", new DeployStack.Command()).AsTask())",
        "'Task.WhenAll'", "one step at a time")]
    [InlineData("await foreach (var item in Remote.ItemsAsync()) { }", "await", "an 'await foreach'", "step's handler")]
    [InlineData("await using (var resource = new Resource()) { }", "await", "an 'await using'", "step's handler")]
    public async Task Spec0083_FR035_AnAwaitOfSomethingThatIsNotTheRun_IsReported(string statement, string at, string what, string instead) {
        var diagnostic = (await AnalyzeAsync(Workflow(statement))).Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF008");
        Text(diagnostic).Should().Be(at);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(what).And.Contain(instead);
    }

    [Fact]
    public async Task Spec0083_FR035_AnAwaitOfTheRun_WithConfigureAwait_AHelper_ALocalFunction_OrARunExtension_IsNotReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            var backup = await run.StepAsync("backup", new BackUpStack.Command()).ConfigureAwait(false);
            await run.DelayAsync(TimeSpan.FromHours(1)).ConfigureAwait(false);
            var approval = await run.WaitAsync(Subject.Approval, TimeSpan.FromDays(1));
            await DeployAsync(run, input);
            await Restore();
            await run.BackUpAsync(input.StackId);
            var either = await (backup.IsSuccess ? run.StepAsync("a", new DeployStack.Command()) : run.StepAsync("b", new DeployStack.Command()));

            async ValueTask Restore() => await run.StepAsync("restore", new RestoreStack.Command());
            """,
            "private static async ValueTask DeployAsync(IWorkflowRun run, Input input) =>\n"
            + "    await run.StepAsync(\"deploy\", new DeployStack.Command { StackId = input.StackId });"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR036_TwoStepsOfOneName_AreReported_AtTheSecond() {
        var diagnostic = (await AnalyzeAsync(Workflow(
            """
            await run.StepAsync("deploy", new DeployStack.Command());
            await run.StepAsync("deploy", new DeployStack.Command());
            """))).Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF009");
        Text(diagnostic).Should().Be("\"deploy\"");
        diagnostic.Location.SourceSpan.Start.Should().BeGreaterThan(diagnostic.AdditionalLocations.Should().ContainSingle().Which.SourceSpan.Start);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'deploy'");
    }

    [Fact]
    public async Task Spec0083_FR036_TwoStepsOfOneName_InAHelperAndTheMethod_AreReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            "await run.StepAsync(\"backup\", new BackUpStack.Command());\nawait BackUpAgainAsync(run);",
            "private static async ValueTask BackUpAgainAsync(IWorkflowRun run) => await run.StepAsync(\"backup\", new BackUpStack.Command());"));

        diagnostics.Select(static d => d.Id).Should().Equal("ELWF009");
    }

    [Theory]
    [InlineData("for (var i = 0; i < 3; i++) { await run.StepAsync(\"deploy\", new DeployStack.Command()); }")]
    [InlineData("foreach (var host in input.Hosts) await run.StepAsync(\"deploy\", new DeployStack.Command { Version = host });")]
    [InlineData("var left = 3; while (left-- > 0) await run.StepAsync(\"deploy\", new DeployStack.Command());")]
    [InlineData("var left = 3; do { await run.StepAsync(\"deploy\", new DeployStack.Command()); } while (--left > 0);")]
    [InlineData("const string Name = \"deploy\"; foreach (var host in input.Hosts) await run.StepAsync(Name, new DeployStack.Command());")]
    public async Task Spec0083_FR036_AStepOfAConstantName_InsideALoop_IsReported(string loop) {
        var diagnostic = (await AnalyzeAsync(Workflow(loop))).Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF010");
        Text(diagnostic).Should().BeOneOf("\"deploy\"", "Name");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("the step 'deploy' inside a loop");
    }

    [Fact]
    public async Task Spec0083_FR036_AHelperThatSendsAStepOfAConstantName_CalledInsideALoop_IsReported_AtTheCall() {
        var diagnostic = (await AnalyzeAsync(Workflow(
            "foreach (var host in input.Hosts) await DeployAsync(run);",
            "private static async ValueTask DeployAsync(IWorkflowRun run) => await run.StepAsync(\"deploy\", new DeployStack.Command());")))
            .Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF010");
        Text(diagnostic).Should().Be("DeployAsync(run)");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("the step 'deploy' through 'DeployAsync'");
    }

    [Fact]
    public async Task Spec0083_FR036_AStepNameFromTheLoopVariable_AStepAfterTheLoop_AndAWaitInALoop_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            foreach (var host in input.Hosts)
                await run.StepAsync($"deploy:{host}", new DeployStack.Command { Version = host });
            for (var i = 0; i < input.Hosts.Count; i++)
                await run.StepAsync("check:" + i, new DeployStack.Command());
            foreach (var host in input.Hosts)
                await run.WaitAsync(Subject.Approval, TimeSpan.FromHours(1));
            foreach (var host in input.Hosts)
                await run.DelayAsync(TimeSpan.FromMinutes(5));
            await run.StepAsync("deploy", new DeployStack.Command());
            """));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"@undo:deploy\"", "it starts with '@'")]
    [InlineData("\"\"", "it is empty")]
    [InlineData("LONG", "it has 129 characters")]
    public async Task Spec0083_FR036_AStepNameTheRunRefuses_IsReported(string name, string reason) {
        if (name == "LONG") name = $"\"{new string('a', 129)}\"";
        var diagnostic = (await AnalyzeAsync(Workflow($"await run.StepAsync({name}, new DeployStack.Command());")))
            .Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF011");
        Text(diagnostic).Should().Be(name);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Theory]
    [InlineData("using (var resource = new Resource()) { await run.StepAsync(\"deploy\", new DeployStack.Command()); }",
        "run.StepAsync(\"deploy\", new DeployStack.Command())", "inside a using statement", "never disposed")]
    [InlineData("using var resource = new Resource();\nawait run.DelayAsync(TimeSpan.FromHours(1));",
        "run.DelayAsync(TimeSpan.FromHours(1))", "inside the scope of a using declaration", "never disposed")]
    [InlineData("try { await run.WaitAsync(Subject.Approval, TimeSpan.FromDays(1)); } finally { Console.WriteLine(); }",
        "run.WaitAsync(Subject.Approval, TimeSpan.FromDays(1))", "inside a try block with a finally", "the finally block never runs")]
    [InlineData("try { } catch (IOException) { await run.DelayUntilAsync(run.StartedAt); } finally { Console.WriteLine(); }",
        "run.DelayUntilAsync(run.StartedAt)", "inside a try block with a finally", "the finally block never runs")]
    [InlineData("lock (Gate) { _ = run.DelayAsync(TimeSpan.Zero); }",
        "run.DelayAsync(TimeSpan.Zero)", "inside a lock", "the lock is never released")]
    public async Task Spec0083_FR037_AStepWaitOrDelay_InsideUsingTryFinallyOrLock_IsReported(string statement, string at,
        string scope, string consequence) {
        var diagnostic = (await AnalyzeAsync(Workflow(statement))).Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF012");
        Text(diagnostic).Should().Be(at);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(scope).And.Contain(consequence);
    }

    [Fact]
    public async Task Spec0083_FR037_AHelperThatSendsSteps_CalledInsideUsing_IsReported_AtTheCall() {
        var diagnostic = (await AnalyzeAsync(Workflow(
            "using (new Resource()) { await DeployAsync(run); }",
            "private static async ValueTask DeployAsync(IWorkflowRun run) => await run.StepAsync(\"deploy\", new DeployStack.Command());")))
            .Should().ContainSingle().Which;

        diagnostic.Id.Should().Be("ELWF012");
        Text(diagnostic).Should().Be("DeployAsync(run)");
    }

    [Fact]
    public async Task Spec0083_FR037_AStepAfterAUsingBlockEnds_InATryWithoutFinally_OrInAFinally_IsNotReported() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            using (var resource = new Resource()) { Console.WriteLine(resource); }
            await run.StepAsync("backup", new BackUpStack.Command());
            try { await run.StepAsync("deploy", new DeployStack.Command()); } catch (IOException) { await run.StepAsync("restore", new RestoreStack.Command()); }
            try { Console.WriteLine(); } finally { await run.DelayAsync(TimeSpan.FromMinutes(1)); }
            """));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR038_AStepWhoseRequestHasNoHandler_IsReported_AtTheRequest_AndAtTheUndo() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            await run.StepAsync("orphan", new Orphan("a"));
            await run.StepAsync("deploy", new DeployStack.Command(), undo: _ => new Orphan("b"));
            """));

        diagnostics.Select(static d => (d.Id, Text(d))).Should().Equal(
            ("ELWF013", "new Orphan(\"a\")"), ("ELWF013", "_ => new Orphan(\"b\")"));
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Sample.Deploys.Orphan' as the step 'orphan'");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("as the undo of the step 'deploy'");
    }

    [Fact]
    public async Task Spec0083_FR038_AStepOfAPlainCommand_AndAPlainUndo_AreSeen_AndReportedWithoutAHandler() {
        var diagnostics = await AnalyzeAsync(Workflow(
            """
            Result notified = await run.StepAsync("notify", new NotifyOwner.Command());
            Result orphaned = await run.StepAsync("orphan", new PlainOrphan("a"));
            Result<BackUpStack.Archive> backup = await run.StepAsync("backup", new BackUpStack.Command(), undo: _ => new PlainOrphan("b"));
            Result plainUndo = await run.StepAsync("notify-2", new NotifyOwner.Command(), undo: _ => new PlainOrphan("c"));
            Result typedUndo = await run.StepAsync("notify-3", new NotifyOwner.Command(), undo: _ => new Orphan("d"));
            await run.StepAsync("notify-4", new NotifyOwner.Command(), undo: _ => new NotifyOwner.Command());
            """));

        diagnostics.Select(static d => (d.Id, Text(d))).Should().Equal(
            ("ELWF013", "new PlainOrphan(\"a\")"), ("ELWF013", "_ => new PlainOrphan(\"b\")"),
            ("ELWF013", "_ => new PlainOrphan(\"c\")"), ("ELWF013", "_ => new Orphan(\"d\")"));
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Sample.Deploys.PlainOrphan' as the step 'orphan'");
        diagnostics[3].GetMessage(CultureInfo.InvariantCulture).Should().Contain("as the undo of the step 'notify-3'");
    }

    [Fact]
    public async Task Spec0083_FR038_ARequestOfAReferencedAssembly_IsNotReported_WhetherItsHandlerIsThereOrNot() {
        var ct = TestContext.Current.CancellationToken;
        var contracts = Compile(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Results;

            namespace Sample.Contracts {
                public sealed record Handled(string Tag) : ICommand<Handled, Unit>;
                public sealed class HandledHandler : IHandler<Handled, Result> {
                    public ValueTask<Result> HandleAsync(Handled command, CancellationToken ct) => ValueTask.FromResult(Result.Success());
                }

                // Handled in a module's implementation, which this build does not reference.
                public sealed record Elsewhere(string Tag) : ICommand<Elsewhere, Unit>;
            }
            """, "Sample.Contracts");
        contracts.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var diagnostics = await AnalyzeAsync(Workflow(
            """
            await run.StepAsync("handled", new Sample.Contracts.Handled("a"));
            await run.StepAsync("elsewhere", new Sample.Contracts.Elsewhere("b"));
            """), contracts.ToMetadataReference());

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR035_AClassThatIsNoWorkflow_IsNotLookedAt() {
        var diagnostics = await AnalyzeAsync(Preamble +
                                             """
                                                 public sealed class Elsewhere {
                                                     public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
                                                         await Task.Delay(1);
                                                         await run.StepAsync("a", new Orphan(DateTime.UtcNow.ToString()));
                                                         await run.StepAsync("a", new Orphan("b"));
                                                         return Result.Success();
                                                     }
                                                 }
                                             }
                                             """);

        diagnostics.Should().BeEmpty();
    }

    // A workflow whose RunAsync runs the statements, with extra members on its class.
    private static string Workflow(string statements, string members = "") {
        return Preamble +
               $$"""
                     [Workflow("deploys.subject")]
                     public sealed class Subject : IWorkflow<Input> {
                         public static readonly Signal<Approval> Approval = new("approval");
                         private static readonly object Gate = new();

                         {{members}}

                         public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
                             {{statements}}
                             return Result.Success();
                         }
                     }
                 }
                 """;
    }

    private static string Text(Diagnostic diagnostic) {
        return diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken)
            .ToString(diagnostic.Location.SourceSpan);
    }

    private static CSharpCompilation Compile(string source, string name = "WorkflowMethodAnalyzerTests",
        MetadataReference? extra = null) {
        var ct = TestContext.Current.CancellationToken;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path));
        return CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            extra is null ? references : references.Append(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    // Asserts the source compiles, and answers what the analyzer reports, in the order of the source.
    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, MetadataReference? extra = null) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(source, extra: extra);
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var diagnostics = await compilation.WithAnalyzers([new WorkflowMethodAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        return [.. diagnostics.OrderBy(static d => d.Location.SourceSpan.Start)];
    }
}
