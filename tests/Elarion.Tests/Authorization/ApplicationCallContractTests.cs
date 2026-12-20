using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The application call is a contract of <c>Elarion.Abstractions</c> (ADR-0245, point 13): a package that references the
/// contracts only enters and leaves it without a friend grant. And it is a fact of the execution context: code that
/// begins or leaves it and then suspends does not change it for the code that started that code and has not awaited it
/// yet. The second holds for compiler state machines and for runtime async (ADR-0092), which the <c>net11.0</c> build of
/// this project compiles with; a mark that leaked to the starter would let it run as the application (spec 0086, FR-018,
/// FR-024).
/// </summary>
public sealed class ApplicationCallContractTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Adr0245_TheApplicationCall_IsAPublicContractOfTheAbstractions() {
        typeof(ApplicationCall).Assembly.GetName().Name.Should().Be("Elarion.Abstractions");
        typeof(ApplicationCall).IsPublic.Should().BeTrue();
        typeof(ApplicationCall.Scope).IsNestedPublic.Should().BeTrue();
    }

    [Fact]
    public void Adr0034_TheAbstractions_GrantTheirInternalsToTheReferenceImplementationOnly() {
        var friends = typeof(ApplicationCall).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(static attribute => attribute.AssemblyName)
            .ToArray();

        friends.Should().BeEquivalentTo("Elarion", "Elarion.Connections");
    }

    [Fact]
    public void Spec0086_TheMark_BeginsLeavesAndRestoresInScopes() {
        ApplicationCall.IsActive.Should().BeFalse();

        using (ApplicationCall.Begin()) {
            ApplicationCall.IsActive.Should().BeTrue();
            using (ApplicationCall.Leave())
                ApplicationCall.IsActive.Should().BeFalse();

            ApplicationCall.IsActive.Should().BeTrue("leaving restores the call it left");
        }

        ApplicationCall.IsActive.Should().BeFalse();
        using (ApplicationCall.Leave())
            ApplicationCall.IsActive.Should().BeFalse("leaving outside a call writes nothing");
    }

    [Fact]
    public async Task Spec0086_FR018_AnAdmittedOperationThatSuspends_DoesNotMarkTheCodeThatStartedIt() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Suspends(release.Task);
        var operation = new AuthorizationDecorator<Probe, Result<bool>>(
            handler, new HandlerMetadata(typeof(Suspends), typeof(Probe), typeof(Result<bool>)), new AdmitsEveryone(),
            "probes.run");

        var running = operation.HandleAsync(new Probe(), Ct);
        var startedAsTheApplication = ApplicationCall.IsActive;
        release.SetResult();
        var answer = await running;

        startedAsTheApplication.Should().BeFalse("the operation's application call is its own, not its starter's");
        handler.RanAsTheApplication.Should().Be((true, true), "the handler runs as the application before and after it suspends");
        answer.Value.Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0086_FR024_AnInvocationThatSuspends_DoesNotLeaveTheCallForTheCodeThatStartedIt() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Suspends(release.Task);
        var services = new ServiceCollection();
        services.AddScoped<IHandler<Probe, Result<bool>>>(_ => handler);
        await using var provider = services.BuildServiceProvider();

        using var call = ApplicationCall.Begin();
        var running = OperationInvoker.InvokeAsync<Probe, bool>(provider, new Probe(), ct: Ct);
        var starterStillTheApplication = ApplicationCall.IsActive;
        release.SetResult();
        await running;

        starterStillTheApplication.Should().BeTrue("the invoker leaves the call for the call it makes, not for its starter");
        handler.RanAsTheApplication.Should().Be((false, false), "a transport is a caller's entry");
        ApplicationCall.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0086_FR018_AStreamStepThatSuspends_DoesNotMarkTheEnumeratingCode() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new StreamAuthorizationDecorator<ProbeStream, bool>(
            new SuspendingStream(release.Task),
            new StreamHandlerMetadata(typeof(SuspendingStream), typeof(ProbeStream), typeof(bool)),
            new AdmitsEveryone(), "probes.stream");

        var started = await operation.HandleAsync(new ProbeStream(), Ct);
        ApplicationCall.IsActive.Should().BeFalse("the start's application call ended with the start");
        await using var items = started.Value!.GetAsyncEnumerator(Ct);
        (await items.MoveNextAsync()).Should().BeTrue();
        items.Current.Should().BeTrue("the first step runs as the application");

        var step = items.MoveNextAsync();
        var enumeratorAsTheApplication = ApplicationCall.IsActive;
        release.SetResult();
        (await step).Should().BeTrue();

        enumeratorAsTheApplication.Should().BeFalse("a step's application call is the step's, not the enumerator's");
        items.Current.Should().BeTrue("the step runs as the application after it suspended");
        ApplicationCall.IsActive.Should().BeFalse();
    }

    public sealed record Probe;

    public sealed record ProbeStream;

    /// <summary>Records whether it ran as the application before and after it suspends on <c>release</c>.</summary>
    private sealed class Suspends(Task release) : IHandler<Probe, Result<bool>> {
        public (bool Before, bool After) RanAsTheApplication { get; private set; }

        public async ValueTask<Result<bool>> HandleAsync(Probe request, CancellationToken ct) {
            var before = ApplicationCall.IsActive;
            await release.WaitAsync(ct);
            RanAsTheApplication = (before, ApplicationCall.IsActive);
            return true;
        }
    }

    /// <summary>Two items: whether each step ran as the application; the second suspends on <c>release</c> first.</summary>
    private sealed class SuspendingStream(Task release) : IStreamHandler<ProbeStream, bool> {
        public ValueTask<Result<IAsyncEnumerable<bool>>> HandleAsync(ProbeStream request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<bool>>.Success(Items(ct)));
        }

        private async IAsyncEnumerable<bool> Items([EnumeratorCancellation] CancellationToken ct) {
            yield return ApplicationCall.IsActive;
            await release.WaitAsync(ct);
            yield return ApplicationCall.IsActive;
        }
    }

    private sealed class AdmitsEveryone : IAuthorizer {
        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(null);
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(null);
        }
    }
}
