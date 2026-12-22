using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Devices;
using Elarion.WebPush;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>
/// The build a stalled run records (spec 0083, FR-032): the identity covers every assembly a run's code can come from, so a
/// deploy that changes only the assembly of a step's handler or answer is a new build, whose nodes replay the stalled runs.
/// Types of other framework assemblies stand in for a module's handler, request and answer, each in an assembly that is
/// neither the entry assembly nor the workflow's.
/// </summary>
public sealed class WorkflowBuildTests {
    private static readonly Assembly HandlerAssembly = typeof(UploadPolicy).Assembly;
    private static readonly Assembly RequestAssembly = typeof(WebPushMessage).Assembly;
    private static readonly Assembly AnswerAssembly = typeof(HmacChallengeVerifier).Assembly;

    [Fact]
    public void Spec0083_FR032_TheBuild_CountsEveryHandler_ItsRequest_AndTheTypeArgumentsOfItsAnswer_ButNotTheRuntime() {
        using var provider = Provider();

        var assemblies = WorkflowBuild.AssembliesOf(provider);

        assemblies.Should().Contain([HandlerAssembly, RequestAssembly, AnswerAssembly],
            "a step's handler and the types it takes and answers live in a module's assemblies");
        assemblies.Should().Contain(typeof(Result).Assembly, "the answer's generic type counts as well");
        assemblies.Should().Contain(typeof(ScriptedWorkflow).Assembly, "the workflow's class counts as before");
        assemblies.Should().NotContain(typeof(List<>).Assembly, "the runtime's assemblies change only with the runtime");
        assemblies.Should().NotContain(static a => a.GetName().Name!.StartsWith("System.", StringComparison.Ordinal)
                                                   || a.GetName().Name!.StartsWith("Microsoft.", StringComparison.Ordinal));
        assemblies.Should().BeInAscendingOrder(static a => a.FullName, StringComparer.Ordinal);
    }

    [Fact]
    public void Spec0083_FR032_AChangeToTheAssemblyOfAStepsHandlerOrAnswerAlone_IsANewBuild_AndNoChangeIsTheSameBuild() {
        using var provider = Provider();
        var assemblies = WorkflowBuild.AssembliesOf(provider);

        var before = WorkflowBuild.Of(assemblies, Versions());
        var again = WorkflowBuild.Of(assemblies.Reverse(), Versions());
        var handlerChanged = WorkflowBuild.Of(assemblies, Versions(HandlerAssembly));
        var answerChanged = WorkflowBuild.Of(assemblies, Versions(AnswerAssembly));

        again.Id.Should().Be(before.Id, "the identity does not depend on the order the assemblies are found in");
        handlerChanged.Id.Should().NotBe(before.Id);
        answerChanged.Id.Should().NotBe(before.Id).And.NotBe(handlerChanged.Id);
        WorkflowBuild.Of(provider).Id.Should().Be(WorkflowBuild.Of(assemblies).Id, "by default each assembly counts by its id");
        before.Id.Should().MatchRegex("^[0-9a-f]{32}$");
    }

    // The registrations of a node whose module registered one handler, as its generated registration does.
    private static ServiceProvider Provider() {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging();
        WorkflowTestRegistration.Add(services, new StepScript());
        services.Add(ServiceDescriptor.KeyedSingleton<HandlerMetadata>(typeof(WebPushMessage),
            new HandlerMetadata(typeof(UploadPolicy), typeof(WebPushMessage), typeof(Result<List<HmacChallengeVerifier>>))));
        return services.BuildServiceProvider();
    }

    // Each assembly's module version id, but a new one for the assemblies changed.
    private static Func<Assembly, string> Versions(params Assembly[] changed) {
        return assembly => assembly.ManifestModule.ModuleVersionId.ToString("N") + (changed.Contains(assembly) ? "+1" : "");
    }
}
