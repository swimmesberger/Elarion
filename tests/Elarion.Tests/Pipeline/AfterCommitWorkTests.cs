using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Identity;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Spec 0086, FR-019, as spec 0088, FR-015 and FR-018, keeps it: after-commit work is the application's code, so a
/// handler that is no operation, which the work sends, runs; and a dispatch by name from the work is still a caller's,
/// checked through the way in. The work records no standing: work an outer-slot decorator queued runs as the operation's
/// does. The pipelines are the ones the generator emits, outermost first: the after-commit stage, the outer slot, the
/// authorization stage of the way in, the handler.
/// </summary>
public sealed class AfterCommitWorkTests {
    private const string PublishPermission = "pages.publish";
    private const string ProbePermission = "probe.run";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What the operation does besides queuing its work.</summary>
    public enum Then {
        Succeed,
        Fail,
        Throw,
        SendRebuild,
        SendFailingRebuild,
        DispatchProbe
    }

    public sealed record Publish(Then Then = Then.Succeed);

    public sealed record Rebuild(bool Fail);

    public sealed record Notify(string From);

    public sealed record Probe;

    /// <summary>What the handlers and the work saw, in order.</summary>
    public sealed class Journal {
        public List<string> Entries { get; } = [];
    }

    /// <summary>A handler that is no operation: the after-commit work sends it.</summary>
    public sealed class NotifyHandler(Journal journal) : IHandler<Notify, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Notify request, CancellationToken ct) {
            journal.Entries.Add($"notified by {request.From}");
            return ValueTask.FromResult(Result<string>.Success("notified"));
        }
    }

    /// <summary>The operation: it queues work that sends <see cref="Notify"/>, then does what the request says.</summary>
    public sealed class PublishHandler(IAfterCommit afterCommit, IServiceProvider services, Journal journal)
        : IHandler<Publish, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(Publish request, CancellationToken ct) {
            afterCommit.Enqueue(work => Work.NotifyAsync(services, journal, "publish", work));
            switch (request.Then) {
                case Then.Fail:
                    return Result<string>.Failure(AppError.BusinessRule("not published"));
                case Then.Throw:
                    throw new InvalidOperationException("publish failed");
                case Then.SendRebuild:
                case Then.SendFailingRebuild:
                    await services.GetRequiredService<IHandler<Rebuild, Result<string>>>()
                        .HandleAsync(new Rebuild(request.Then == Then.SendFailingRebuild), ct);
                    break;
                case Then.DispatchProbe:
                    afterCommit.Enqueue(work => Work.DispatchProbeAsync(services, journal, work));
                    break;
            }

            return "published";
        }
    }

    /// <summary>A handler that is no operation, sent by the operation; it queues work of its own.</summary>
    public sealed class RebuildHandler(IAfterCommit afterCommit, IServiceProvider services, Journal journal)
        : IHandler<Rebuild, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Rebuild request, CancellationToken ct) {
            afterCommit.Enqueue(work => Work.NotifyAsync(services, journal, "rebuild", work));
            return ValueTask.FromResult(request.Fail
                ? Result<string>.Failure(AppError.BusinessRule("not rebuilt"))
                : Result<string>.Success("rebuilt"));
        }
    }

    /// <summary>An operation reached by name, which the user of these tests may not call.</summary>
    public sealed class ProbeHandler : IHandler<Probe, Result<bool>> {
        public ValueTask<Result<bool>> HandleAsync(Probe request, CancellationToken ct) {
            return ValueTask.FromResult<Result<bool>>(true);
        }
    }

    /// <summary>
    /// An application's decorator in the outer slot, outside authorization: it queues work, then calls the operation, or
    /// answers for it without calling it (a cache would).
    /// </summary>
    public sealed class QueuingOuterDecorator(
        IHandler<Publish, Result<string>> inner,
        IAfterCommit afterCommit,
        IServiceProvider services,
        Journal journal,
        string? answer
    ) : IHandler<Publish, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Publish request, CancellationToken ct) {
            afterCommit.Enqueue(work => Work.NotifyAsync(services, journal, "outer", work));
            return answer is null ? inner.HandleAsync(request, ct) : ValueTask.FromResult(Result<string>.Success(answer));
        }
    }

    [Fact]
    public async Task Spec0086_FR019_TheWorkOfAnAdmittedOperation_SendsAHandlerThatIsNoOperation_WhichRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        var answer = await Operation(scope.ServiceProvider).HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("published");
        journal.Entries.Should().Equal("notified by publish", "publish: ran");
    }

    [Fact]
    public async Task Spec0086_FR019_TheWorkOfAnAnonymousOperation_SendsAHandlerThatIsNoOperation_WhichRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context(anonymous: true));
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();
        // The way in of an [AllowAnonymous] operation has no authorization stage.
        var operation = AfterCommit(scope.ServiceProvider, Handler<PublishHandler>(scope.ServiceProvider));

        var answer = await operation.HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("published");
        journal.Entries.Should().Equal("notified by publish", "publish: ran");
    }

    [Fact]
    public async Task Spec0086_FR019_TheWorkOfANestedHandlerThatIsNoOperation_RunsWithTheOutermostOnes() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        var answer = await Operation(scope.ServiceProvider).HandleAsync(new Publish(Then.SendRebuild), Ct);

        answer.Value.Should().Be("published");
        journal.Entries.Should().Equal(
            "notified by publish", "publish: ran",
            "notified by rebuild", "rebuild: ran");
    }

    [Fact]
    public async Task Spec0086_FR019_TheWorkOfANestedHandlerThatFails_IsDropped_AndTheOutermostOnesRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        await Operation(scope.ServiceProvider).HandleAsync(new Publish(Then.SendFailingRebuild), Ct);

        journal.Entries.Should().Equal("notified by publish", "publish: ran");
    }

    [Fact]
    public async Task Spec0088_FR015_TheWorkOfAHandlerThatIsNoOperation_SentByTheApplication_Runs() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();
        var rebuild = scope.ServiceProvider.GetRequiredService<IHandler<Rebuild, Result<string>>>();

        (await rebuild.HandleAsync(new Rebuild(false), Ct)).Value.Should().Be("rebuilt");

        journal.Entries.Should().Equal("notified by rebuild", "rebuild: ran");
    }

    [Theory]
    [InlineData(Then.Fail)]
    [InlineData(Then.Throw)]
    public async Task Spec0086_FR019_TheWorkOfAnOperationThatFailsOrThrows_IsDropped(Then then) {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        try {
            await Operation(scope.ServiceProvider).HandleAsync(new Publish(then), Ct);
        }
        catch (InvalidOperationException) when (then == Then.Throw) { }

        journal.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0086_FR019_ARefusedCall_RunsNoWork_NotEvenWhatTheOuterSlotQueued() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context(mayPublish: false));
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        var refused = await Operation(scope.ServiceProvider, outer: true).HandleAsync(new Publish(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        journal.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0088_FR018_WorkTheOuterSlotQueued_Runs_WhenTheSlotAnswersWithoutTheOperation() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context(mayPublish: false));
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        var answer = await Operation(scope.ServiceProvider, outer: true, outerAnswer: "cached").HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("cached");
        journal.Entries.Should().Equal(["notified by outer", "outer: ran"],
            "the call succeeded, and its work records nothing of who queued it");
    }

    [Fact]
    public async Task Spec0088_FR018_WorkTheOuterSlotQueued_ForAnAdmittedCall_RunsBeforeTheOperations() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        await Operation(scope.ServiceProvider, outer: true).HandleAsync(new Publish(), Ct);

        journal.Entries.Should().Equal(
            "notified by outer", "outer: ran", "notified by publish", "publish: ran");
    }

    [Fact]
    public async Task Spec0086_FR024_ADispatchByNameFromTheWork_ChecksTheCaller() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context());
        var journal = scope.ServiceProvider.GetRequiredService<Journal>();

        await Operation(scope.ServiceProvider).HandleAsync(new Publish(Then.DispatchProbe), Ct);

        journal.Entries.Should().Equal(
            "notified by publish", "publish: ran", "probe: Forbidden");
    }

    // The operation's way in as the generator wires it: the after-commit stage outermost, optionally the outer slot, then
    // the authorization stage that checks the operation permission.
    private static IHandler<Publish, Result<string>> Operation(
        IServiceProvider services, bool outer = false, string? outerAnswer = null) {
        IHandler<Publish, Result<string>> handler = new AuthorizationDecorator<Publish, Result<string>>(
            Handler<PublishHandler>(services),
            new HandlerMetadata(typeof(PublishHandler), typeof(Publish), typeof(Result<string>)),
            services.GetRequiredService<IAuthorizer>(),
            PublishPermission);
        if (outer)
            handler = new QueuingOuterDecorator(
                handler, services.GetRequiredService<IAfterCommit>(), services, services.GetRequiredService<Journal>(),
                outerAnswer);
        return AfterCommit(services, handler);
    }

    private static IHandler<TRequest, TResponse> AfterCommit<TRequest, TResponse>(
        IServiceProvider services, IHandler<TRequest, TResponse> inner) {
        return new AfterCommitDecorator<TRequest, TResponse>(
            inner,
            services.GetRequiredService<AfterCommitWork>(),
            new HandlerMetadata(inner.GetType(), typeof(TRequest), typeof(TResponse)));
    }

    private static T Handler<T>(IServiceProvider services) where T : class {
        return ActivatorUtilities.CreateInstance<T>(services);
    }

    private static ServiceProvider Services() {
        var services = new ServiceCollection()
            .AddLogging()
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization()
            .AddElarionAfterCommit();
        services.AddScoped<Journal>();
        services.AddSingleton(new OperationDispatcher().Map<Probe, bool>(ProbePermission).Freeze());
        // The handlers that are no operation, as the generator wires them: the after-commit stage, then the handler.
        services.AddScoped<IHandler<Notify, Result<string>>>(static sp => AfterCommit(sp, Handler<NotifyHandler>(sp)));
        services.AddScoped<IHandler<Rebuild, Result<string>>>(static sp => AfterCommit(sp, Handler<RebuildHandler>(sp)));
        // The operation, registered as its handler and as its way in, whose authorization stage checks who may call.
        services.AddScoped<IHandler<Probe, Result<bool>>>(static sp => ProbePipeline(sp, wayIn: false));
        services.AddScoped<IOperation<Probe, Result<bool>>>(static sp =>
            new Operation<Probe, Result<bool>>(ProbePipeline(sp, wayIn: true)));
        services.AddKeyedSingleton<IOperationGate>(typeof(Probe),
            new AuthorizationGate(new HandlerMetadata(typeof(ProbeHandler), typeof(Probe), typeof(Result<bool>)),
                ProbePermission));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static IHandler<Probe, Result<bool>> ProbePipeline(IServiceProvider sp, bool wayIn) {
        return AfterCommit<Probe, Result<bool>>(sp, wayIn
            ? new AuthorizationDecorator<Probe, Result<bool>>(
                new ProbeHandler(),
                new HandlerMetadata(typeof(ProbeHandler), typeof(Probe), typeof(Result<bool>)),
                sp.GetRequiredService<IAuthorizer>(),
                ProbePermission)
            : new ProbeHandler());
    }

    private static DispatchScopeContext Context(bool mayPublish = true, bool anonymous = false) {
        var context = new DispatchScopeContext();
        context.Set(anonymous
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "rita"), new Claim("permission", mayPublish ? PublishPermission : "pages.read")],
                "test")));
        return context;
    }

    /// <summary>The after-commit work of these tests; each records what it saw.</summary>
    private static class Work {
        public static async ValueTask NotifyAsync(IServiceProvider services, Journal journal, string from,
            CancellationToken ct) {
            var notified = await services.GetRequiredService<IHandler<Notify, Result<string>>>()
                .HandleAsync(new Notify(from), ct);
            journal.Entries.Add(notified.IsSuccess ? $"{from}: ran" : $"{from}: refused {notified.Error?.Kind}");
        }

        public static async ValueTask DispatchProbeAsync(IServiceProvider services, Journal journal,
            CancellationToken ct) {
            var probed = await services.GetRequiredService<OperationDispatcher>()
                .DispatchAsync(ProbePermission, new Probe(), services, ct);
            journal.Entries.Add(probed.IsSuccess ? "probe: admitted" : $"probe: {probed.Error!.Kind}");
        }
    }
}
