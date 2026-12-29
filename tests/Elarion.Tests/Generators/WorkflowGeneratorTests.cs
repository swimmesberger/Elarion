using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[Workflow]</c> (spec 0083, FR-001, FR-004): a class with the attribute gets a descriptor in its module's
/// registration, behind the module's switch, with its input's JSON metadata from the host's options and its former names;
/// a class the store could not make is <c>ELWF001</c>, two workflows of one name <c>ELWF002</c>, a constructor with
/// parameters <c>ELWF003</c>.
/// </summary>
public sealed class WorkflowGeneratorTests {
    private const string Preamble =
        """
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Workflows;

        #nullable enable
        namespace Sample.Deploys {
            [AppModule("Deploys")]
            public static class DeploysModule { }

            public sealed record DeployInput(string Stack);

            public sealed record Approval(bool Granted);

        """;

    [Fact]
    public void Spec0083_FR001_FR004_AWorkflow_IsRegisteredWithItsModule_WithItsNameAliasesAndInputMetadata() {
        var result = Run(Workflow("""[Workflow("deploys.safe", Aliases = new[] { "deploys.old", "deploys.older" })]"""));

        var registration = File(result, "DeploysWorkflowExtensions.g.cs");
        registration.Should().Contain("public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddDeploysWorkflows(")
            .And.Contain("Name = \"deploys.safe\",")
            .And.Contain("Aliases = new string[] { \"deploys.old\", \"deploys.older\" },")
            .And.Contain("Module = \"Deploys\",")
            .And.Contain("WorkflowType = typeof(global::Sample.Deploys.SafeDeploy),")
            .And.Contain("InputType = typeof(global::Sample.Deploys.DeployInput),")
            .And.Contain("(global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::Sample.Deploys.DeployInput>)options.GetTypeInfo(typeof(global::Sample.Deploys.DeployInput))")
            .And.Contain("RunAsync = static (input, run) => new global::Sample.Deploys.SafeDeploy().RunAsync((global::Sample.Deploys.DeployInput)input, run),")
            .And.NotContain("System.Reflection");
        File(result, "Sample_Deploys_DeploysModuleElarionModuleServices.WorkflowUses.g.cs").Should()
            .Contain("Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.Workflows, Module = \"Deploys\", Handler = \"SafeDeploy\"");

        Generated(result).Should().Contain(
                "static partial void AddWorkflows(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)")
            .And.Contain("global::Sample.Deploys.DeploysWorkflowExtensions.AddDeploysWorkflows(services);")
            .And.Contain("        AddWorkflows(services);");
    }

    [Fact]
    public void Spec0083_FR001_AWorkflowWithoutAliases_HasAnEmptyList() {
        File(Run(Workflow("""[Workflow("deploys.safe")]""")), "DeploysWorkflowExtensions.g.cs")
            .Should().Contain("Aliases = global::System.Array.Empty<string>(),");
    }

    [Theory]
    [InlineData("""[Workflow("")]""", "it is empty")]
    [InlineData("""[Workflow("deploys safe")]""", "' ' is not allowed")]
    [InlineData("""[Workflow("deploys.safe", Aliases = new[] { "9old" })]""", "the former name '9old' cannot be used")]
    public void Spec0083_FR001_AnInvalidName_IsReported_SayingWhy(string attribute, string reason) {
        var result = Run(Workflow(attribute), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF001");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Deploys.SafeDeploy").And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DeploysWorkflowExtensions.g.cs"));
    }

    [Theory]
    [InlineData("""
                [Workflow("deploys.plain")]
                public sealed class Plain { }
                """, "it does not implement IWorkflow<TInput>")]
    [InlineData("""
                [Workflow("deploys.abstract")]
                public abstract class Plain : IWorkflow<DeployInput> {
                    public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                }
                """, "it is abstract or static")]
    [InlineData("""
                [Workflow("deploys.generic")]
                public sealed class Plain<T> : IWorkflow<DeployInput> {
                    public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                }
                """, "is generic")]
    [InlineData("""
                [Workflow("deploys.twice")]
                public sealed class Plain : IWorkflow<DeployInput>, IWorkflow<string> {
                    public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                    public ValueTask<Result> RunAsync(string input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                }
                """, "more than once")]
    public void Spec0083_FR001_AClassTheStoreCannotMake_IsReported_SayingWhy(string members, string reason) {
        var result = Run(Preamble + members + "\n}\n", expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void Spec0083_FR001_TwoWorkflowsOfOneName_AreBothReported_AndNeitherIsRegistered() {
        var result = Run(Preamble +
                         """
                             [Workflow("deploys.safe")]
                             public sealed class SafeDeploy : IWorkflow<DeployInput> {
                                 public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                             }

                             [Workflow("deploys.careful", Aliases = new[] { "deploys.safe" })]
                             public sealed class CarefulDeploy : IWorkflow<DeployInput> {
                                 public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                             }
                         }
                         """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF002");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Deploys.SafeDeploy")
            .And.Contain("Sample.Deploys.CarefulDeploy").And.Contain("'deploys.safe'");
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DeploysWorkflowExtensions.g.cs"));
    }

    [Theory]
    [InlineData("public sealed class SafeDeploy(int retries) : IWorkflow<DeployInput> {")]
    [InlineData("public sealed class SafeDeploy : IWorkflow<DeployInput> {\n public SafeDeploy(string stack) { }")]
    public void Spec0083_FR001_AConstructorWithParameters_IsReported(string declaration) {
        var result = Run(Preamble +
                         $$"""
                               [Workflow("deploys.safe")]
                               {{declaration}}
                                   public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                               }
                           }
                           """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF003");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Deploys.SafeDeploy")
            .And.Contain("takes no dependencies");
    }

    [Fact]
    public void Spec0083_FR001_AParameterlessConstructor_IsAccepted() {
        Run(Preamble +
            """
                [Workflow("deploys.safe")]
                public sealed class SafeDeploy : IWorkflow<DeployInput> {
                    public SafeDeploy() { }
                    public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                }
            }
            """).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Spec0083_FR001_AWorkflowInNoModule_IsReported() {
        var result = Run(Preamble +
                         """
                         }

                         namespace Sample.Elsewhere {
                             using System.Threading.Tasks;
                             using Elarion.Abstractions;
                             using Elarion.Abstractions.Workflows;

                             [Workflow("stray.work")]
                             public sealed class Stray : IWorkflow<Sample.Deploys.DeployInput> {
                                 public ValueTask<Result> RunAsync(Sample.Deploys.DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                             }
                         }
                         """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Elsewhere.Stray")
            .And.Contain("under no [AppModule]");
    }

    [Fact]
    public void Spec0083_FR017_TheSignalsOfAWorkflow_AreListedInItsDescriptor_InTheOrderOfTheirNames() {
        var result = Run(WithSignals(
            """
            public static readonly Signal<Approval> Veto = new("veto");
            public const string ApprovalName = "approval";
            public static readonly Signal<Approval> Approval = new Signal<Approval>(ApprovalName);

            // The spec's example, as it compiles: a wait that timed out answers null.
            private static async ValueTask<Result> DecideAsync(IWorkflowRun run) {
                var approval = await run.WaitAsync(Approval, timeout: System.TimeSpan.FromDays(3));
                if (approval is not { Granted: true }) return AppError.BusinessRule("The deployment was not approved.");
                await run.DelayAsync(System.TimeSpan.FromHours(1));
                await run.DelayUntilAsync(run.StartedAt.AddDays(1));
                return Result.Success();
            }
            """));

        File(result, "DeploysWorkflowExtensions.g.cs").Should().Contain(
            "Signals = new global::Elarion.Abstractions.Workflows.Signal[] { global::Sample.Deploys.SafeDeploy.Approval, "
            + "global::Sample.Deploys.SafeDeploy.Veto },");
    }

    [Fact]
    public void Spec0083_FR017_AWorkflowWithoutSignals_ListsNone() {
        File(Run(Workflow("""[Workflow("deploys.safe")]""")), "DeploysWorkflowExtensions.g.cs").Should().NotContain("Signals =");
    }

    [Theory]
    [InlineData("public readonly Signal<Approval> Approval = new(\"approval\");", "it is an instance field")]
    [InlineData("public static Signal<Approval> Approval = new(\"approval\");", "it is not readonly")]
    [InlineData("public static Signal<Approval> Approval { get; } = new(\"approval\");", "it is a property")]
    [InlineData("private static readonly Signal<Approval> Approval = new(\"approval\");", "it is private or protected")]
    public void Spec0083_FR017_ASignalThatIsNoStaticReadonlyFieldOfItsWorkflow_IsReported(string member, string reason) {
        var result = Run(WithSignals(member), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF004");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Approval'")
            .And.Contain("Sample.Deploys.SafeDeploy").And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DeploysWorkflowExtensions.g.cs"));
    }

    [Theory]
    [InlineData("public static readonly Signal<Approval> Approval = Make();\n"
                + "private static Signal<Approval> Make() => new(\"approval\");", "its name is not a constant")]
    [InlineData("public static readonly Signal<Approval> Approval = new(\"an approval\");", "' ' is not allowed")]
    [InlineData("public static readonly Signal<Approval> Approval = new(\"\");", "it is empty")]
    public void Spec0083_FR017_ASignalWhoseNameTheBuildCannotUse_IsReported(string member, string reason) {
        var result = Run(WithSignals(member), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF005");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Approval'").And.Contain(reason);
    }

    [Fact]
    public void Spec0083_FR017_TwoSignalsOfOneName_AreReported() {
        var result = Run(WithSignals(
            """
            public static readonly Signal<Approval> Approval = new("approval");
            public static readonly Signal<Approval> Consent = new("approval");
            """), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF006");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Approval'").And.Contain("'Consent'")
            .And.Contain("'approval'").And.Contain("Sample.Deploys.SafeDeploy");
    }

    [Fact]
    public void Spec0083_FR017_ASignalsValueType_IsARootOfTheModulesJsonMetadata() {
        var result = SharedJsonMetadataGeneratorTests.Run(
            WithSignals("public static readonly Signal<Decision> Decided = new(\"decided\");")
                .Replace("public sealed record Approval(bool Granted);", "public sealed record Decision(bool Granted, string By);"),
            "Sample.Deploys");

        SharedJsonMetadataGeneratorTests.DescribedTypes(
                SharedJsonMetadataGeneratorTests.Generated(result, "class DeploysModuleElarionJsonMetadata"))
            .Should().Contain(["global::Sample.Deploys.Decision", "global::Sample.Deploys.DeployInput"]);
    }

    [Fact]
    public void Spec0083_FR047_AScheduledWorkflow_GetsTheScheduleInItsDescriptor_WithTheCodeThatCreatesItsInput() {
        var result = Run(Preamble +
                         """
                             public sealed class Nightly { }

                             [Workflow("deploys.nightly")]
                             [Schedule(Cron = "0 0 6 * * 1", TimeZone = "Europe/Vienna", Enabled = "${Deploys:Nightly:-true}")]
                             public sealed class NightlyDeploy : IWorkflow<Nightly> {
                                 public ValueTask<Result> RunAsync(Nightly input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                             }
                         }
                         """, withHandlers: true);

        File(result, "DeploysWorkflowExtensions.g.cs").Should()
            .Contain("Schedule = new global::Elarion.Abstractions.Jobs.JobSchedule")
            .And.Contain("Cron = \"0 0 6 * * 1\",")
            .And.Contain("TimeZone = \"Europe/Vienna\",")
            .And.Contain("Enabled = \"${Deploys:Nightly:-true}\",")
            .And.Contain("CreateCommand = static () => new global::Sample.Deploys.Nightly(),")
            .And.Contain(
                "ScheduleCommandType = typeof(global::Elarion.Abstractions.Workflows.WorkflowScheduleCommand<global::Sample.Deploys.NightlyDeploy>),");
    }

    [Fact]
    public void Spec0083_FR047_AWorkflowWithoutASchedule_HasNone() {
        File(Run(Workflow("""[Workflow("deploys.safe")]""")), "DeploysWorkflowExtensions.g.cs")
            .Should().NotContain("Schedule");
    }

    [Theory]
    [InlineData("public sealed record Needs(string Stack);", "it has no accessible constructor without parameters")]
    [InlineData("public sealed class Needs { public required string Stack { get; init; } }", "its member 'Stack' is required")]
    [InlineData("public abstract class Needs { }", "it is abstract")]
    public void Spec0083_FR047_AScheduleOnAWorkflowWhoseInputNeedsValues_IsELWF014_AndNothingIsRegistered(string input,
        string reason) {
        var result = Run(Preamble +
                         $$"""
                               {{input}}

                               [Workflow("deploys.nightly")]
                               [Schedule(Every = "1h")]
                               public sealed class NightlyDeploy : IWorkflow<Needs> {
                                   public ValueTask<Result> RunAsync(Needs input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                               }
                           }
                           """, expectErrors: true, withHandlers: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF014");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Deploys.NightlyDeploy")
            .And.Contain("'Sample.Deploys.Needs'").And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DeploysWorkflowExtensions.g.cs"));
    }

    [Theory]
    [InlineData("""[Schedule(Every = "5s")]""", "under ten seconds")]
    [InlineData("""[Schedule(Cron = "0 0 6 * * 1", Every = "1h")]""", "both Cron and Every")]
    [InlineData("""[Schedule]""", "neither Cron nor Every")]
    public void Spec0083_FR047_AWorkflowScheduleTheBuildCannotUse_IsELWF001(string schedule, string reason) {
        var result = Run(Preamble +
                         $$"""
                               public sealed class Nightly { }

                               [Workflow("deploys.nightly")]
                               {{schedule}}
                               public sealed class NightlyDeploy : IWorkflow<Nightly> {
                                   public ValueTask<Result> RunAsync(Nightly input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                               }
                           }
                           """, expectErrors: true, withHandlers: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("its [Schedule] cannot be used").And.Contain(reason);
    }

    [Fact]
    public void Spec0083_FR047_AScheduledWorkflowWhoseNameLeavesNoRoomForTheSchedulesJob_IsELWF001() {
        var name = "deploys." + new string('n', 115);
        var result = Run(Preamble +
                         $$"""
                               public sealed class Nightly { }

                               [Workflow("{{name}}")]
                               [Schedule(Every = "1h")]
                               public sealed class NightlyDeploy : IWorkflow<Nightly> {
                                   public ValueTask<Result> RunAsync(Nightly input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                               }
                           }
                           """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWF001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("longer than 119 characters")
            .And.Contain(name + ".schedule");
    }

    [Fact]
    public void IrrelevantEdit_ReusesWorkflowOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new WorkflowRegistrationGenerator(),
            Workflow("""[Workflow("deploys.safe", Aliases = new[] { "deploys.old" })]"""),
            "Workflows", "WorkflowsCombined");
    }

    private static string WithSignals(string members) {
        return Preamble +
               $$"""
                     [Workflow("deploys.safe")]
                     public sealed class SafeDeploy : IWorkflow<DeployInput> {
                         {{members}}
                         public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                     }
                 }
                 """;
    }

    private static string Workflow(string attribute) {
        return Preamble +
               $$"""
                     {{attribute}}
                     public sealed class SafeDeploy : IWorkflow<DeployInput> {
                         public ValueTask<Result> RunAsync(DeployInput input, IWorkflowRun run) => ValueTask.FromResult(Result.Success());
                     }
                 }
                 """;
    }

    // Runs the generator with the module services generator, as a real build does, and asserts that the source and
    // everything generated compile, unless the test expects an error.
    // withHandlers runs the handler generator too, which leaves [Schedule] on a workflow to the workflow generator.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false, bool withHandlers = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "WorkflowGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        if (!expectErrors)
            compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        ISourceGenerator[] generators = withHandlers
            ? [
                new WorkflowRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                new HandlerRegistrationGenerator().AsSourceGenerator()
            ]
            : [new WorkflowRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()];
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors) {
            result.Diagnostics.Should().BeEmpty();
            output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        }

        return result;
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return string.Concat(result.GeneratedTrees.Select(static tree => tree.GetText().ToString()));
    }

    private static string File(GeneratorDriverRunResult result, string name) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), name, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
