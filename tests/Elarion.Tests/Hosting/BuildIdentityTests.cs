using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Agents;
using Elarion.Blobs;
using Elarion.Devices;
using Elarion.Hosting;
using Elarion.JsonRpc;
using Elarion.Schema;
using Elarion.Tests.Workflows;
using Elarion.WebPush;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The identity of a build (ADR-0315), which a stalled run records (spec 0083, FR-032): it
/// covers every assembly the composed code lives in, so a deploy that changes only the assembly of a step's handler or answer
/// is a new build, whose nodes replay the stalled runs.
/// Types of other framework assemblies stand in for a module's handler, request and answer, each in an assembly that is
/// neither the entry assembly nor the workflow's.
/// </summary>
public sealed class BuildIdentityTests {
    private static readonly Assembly HandlerAssembly = typeof(UploadPolicy).Assembly;
    private static readonly Assembly RequestAssembly = typeof(WebPushMessage).Assembly;
    private static readonly Assembly AnswerAssembly = typeof(HmacChallengeVerifier).Assembly;

    [Fact]
    public void Spec0083_FR032_TheBuild_CountsEveryHandler_ItsRequest_AndTheTypeArgumentsOfItsAnswer_ButNotTheRuntime() {
        using var provider = Provider();

        var assemblies = BuildIdentity.AssembliesOf(provider);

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
        var assemblies = BuildIdentity.AssembliesOf(provider);

        var before = BuildIdentity.Of(assemblies, Versions());
        var again = BuildIdentity.Of(assemblies.Reverse(), Versions());
        var handlerChanged = BuildIdentity.Of(assemblies, Versions(HandlerAssembly));
        var answerChanged = BuildIdentity.Of(assemblies, Versions(AnswerAssembly));

        again.Value.Should().Be(before.Value, "the identity does not depend on the order the assemblies are found in");
        handlerChanged.Value.Should().NotBe(before.Value);
        answerChanged.Value.Should().NotBe(before.Value).And.NotBe(handlerChanged.Value);
        BuildIdentity.Of(provider).Value.Should().Be(BuildIdentity.Of(assemblies).Value, "by default each assembly counts by its id");
        before.Value.Should().MatchRegex("^[0-9a-f]{32}$");
    }

    // An enum in a library of its own is a contract as soon as a request has a member of it, and no registration names that library.
    [Fact]
    public void Spec0162_FR009_TheBuild_CountsWhatItsAssembliesReference_DirectlyOrNot() {
        var agents = typeof(AgentToolCatalog).Assembly;
        var protocol = typeof(JsonRpcDispatcher).Assembly;
        var schema = typeof(OperationSchemaExporter).Assembly;
        agents.GetReferencedAssemblies().Should().NotContain(name => name.Name == schema.GetName().Name, "only the protocol uses it");
        HashSet<Assembly> assemblies = [agents];

        BuildIdentity.AddReferenced(assemblies);

        assemblies.Should().Contain([agents, protocol, schema]);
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
