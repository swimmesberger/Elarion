using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Elarion.Tests.Services;
using Elarion.Tests.WayIn;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0088, scenario "Two registrations" (FR-001 to FR-005, FR-011): an operation is registered as the handler the
/// application resolves and as the way in a transport resolves, the way in runs the handler's stages in their order and
/// checks who may call, and a refusal of the way in is seen as a refusal of the handler's pipeline is. The pipelines are
/// those the generators wrote for <see cref="WayInTestsModule"/>.
/// </summary>
public sealed class TwoRegistrationsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ClaimsPrincipal Holder = User("holder", "wayIn.guarded", "wayIn.feed");
    private static readonly ClaimsPrincipal Stranger = User("stranger");

    [Fact]
    public async Task Spec0088_FR001_AnOperation_IsResolvableAsTheWayIn_AndAsTheHandler_WithOneLifetime() {
        var services = Services(out _, out _);
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = host.CreateDispatchScope(Caller(Holder));

        scope.ServiceProvider.GetService<IOperation<Guarded.Command, Result<string>>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IHandler<Guarded.Command, Result<string>>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IStreamOperation<Feed.Request, string>>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IStreamHandler<Feed.Request, string>>().Should().NotBeNull();
        Lifetime(services, typeof(IOperation<Guarded.Command, Result<string>>))
            .Should().Be(Lifetime(services, typeof(IHandler<Guarded.Command, Result<string>>)));
        Lifetime(services, typeof(IStreamOperation<Feed.Request, string>))
            .Should().Be(Lifetime(services, typeof(IStreamHandler<Feed.Request, string>)));
    }

    [Fact]
    public async Task Spec0088_FR002_AHandlerThatIsNoOperation_IsNotResolvableAsTheWayIn() {
        await using var host = Start(out var stages, out _);
        var probe = host.GetRequiredService<IServiceProviderIsService>();

        probe.IsService(typeof(IHandler<Chore.Command, Result<string>>)).Should().BeTrue();
        probe.IsService(typeof(IOperation<Chore.Command, Result<string>>)).Should().BeFalse();
        probe.IsService(typeof(IStreamHandler<ChoreFeed.Request, string>)).Should().BeTrue();
        probe.IsService(typeof(IStreamOperation<ChoreFeed.Request, string>)).Should().BeFalse();
        stages.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0088_FR004_ACallThroughTheWayIn_RunsEveryStageOfTheHandler_InTheSameOrder() {
        await using var host = Start(out var stages, out _);
        await using var scope = host.CreateDispatchScope(Caller(Holder));

        var asTheHandler = await scope.ServiceProvider.GetRequiredService<IHandler<Guarded.Command, Result<string>>>()
            .HandleAsync(new Guarded.Command(), Ct);
        var handlerStages = stages.Seen;
        stages.Clear();
        var throughTheWayIn = await scope.ServiceProvider
            .GetRequiredService<IOperation<Guarded.Command, Result<string>>>().HandleAsync(new Guarded.Command(), Ct);

        asTheHandler.Value.Should().Be("guarded ran");
        throughTheWayIn.Value.Should().Be("guarded ran");
        handlerStages.Should().Equal(
            "outer Guarded", "admitted Guarded", "inner Guarded", "handler Guarded", "outer Guarded ok");
        stages.Seen.Should().Equal(handlerStages);
    }

    [Fact]
    public async Task Spec0088_FR005_ACallTheWayInRefuses_IsSeenByTracing_TheAuditOutcomeObserver_AndTheOuterSlot() {
        using var activities = new ActivityCollector(HandlerTelemetry.ActivitySourceName);
        using var root = new Activity("refused").Start();
        await using var host = Start(out var stages, out var audit);
        await using var scope = host.CreateDispatchScope(Caller(Stranger));

        var refused = await scope.ServiceProvider.GetRequiredService<IOperation<Guarded.Command, Result<string>>>()
            .HandleAsync(new Guarded.Command(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        stages.Seen.Should().Equal("outer Guarded", "outer Guarded Forbidden");
        audit.Records.Should().ContainSingle().Which.Outcome.Should().Be(AuditOutcome.Denied);
        activities.Activities.Should().ContainSingle(activity => activity.TraceId == root.TraceId
                                                                 && activity.DisplayName == "handle Guarded")
            .Which.GetTagItem("elarion.authorization.outcome").Should().Be("forbidden");
    }

    [Fact]
    public async Task Spec0088_FR005_AStartTheWayInRefuses_IsSeenByTracing_AndTheOuterSlot() {
        using var activities = new ActivityCollector(HandlerTelemetry.ActivitySourceName);
        using var root = new Activity("refused stream").Start();
        await using var host = Start(out var stages, out _);
        await using var scope = host.CreateDispatchScope(Caller(Stranger));

        var refused = await scope.ServiceProvider.GetRequiredService<IStreamOperation<Feed.Request, string>>()
            .HandleAsync(new Feed.Request(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        stages.Seen.Should().Equal("outer Feed", "outer Feed Forbidden");
        activities.Activities.Should().Contain(activity => activity.TraceId == root.TraceId
                                                           && activity.DisplayName.Contains(nameof(Feed)));
    }

    // The way in is told by its construction what it checks: who may call, whatever code calls it. The handler, inside an
    // application call, does not ask.
    [Fact]
    public async Task Spec0088_FR006_TheWayIn_ChecksWhoMayCall_InsideAnApplicationCallToo() {
        await using var host = Start(out var stages, out _);
        await using var scope = host.CreateDispatchScope(Caller(Stranger));
        using var call = ApplicationCall.Begin();

        var throughTheWayIn = await scope.ServiceProvider
            .GetRequiredService<IOperation<Guarded.Command, Result<string>>>().HandleAsync(new Guarded.Command(), Ct);
        var streamThroughTheWayIn = await scope.ServiceProvider
            .GetRequiredService<IStreamOperation<Feed.Request, string>>().HandleAsync(new Feed.Request(), Ct);
        var asTheHandler = await scope.ServiceProvider.GetRequiredService<IHandler<Guarded.Command, Result<string>>>()
            .HandleAsync(new Guarded.Command(), Ct);

        throughTheWayIn.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        streamThroughTheWayIn.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        asTheHandler.Value.Should().Be("guarded ran");
        stages.Seen.Should().NotContain("handler Feed");
    }

    [Fact]
    public async Task Spec0088_FR009_AnAllowAnonymousOperation_AdmitsEveryCaller_ThroughTheWayIn() {
        await using var host = Start(out _, out _);
        await using var scope = host.CreateDispatchScope(Caller(new ClaimsPrincipal(new ClaimsIdentity())));

        var admitted = await scope.ServiceProvider.GetRequiredService<IOperation<Open.Query, Result<string>>>()
            .HandleAsync(new Open.Query(), Ct);

        admitted.Value.Should().Be("open ran");
    }

    [Fact]
    public async Task Spec0088_FR011_TheOperationSender_CallsTheWayIn_InTheScopeItIsResolvedFrom() {
        await using var host = Start(out var stages, out _);
        await using var strangers = host.CreateDispatchScope(Caller(Stranger));
        await using var holders = host.CreateDispatchScope(Caller(Holder));

        var refused = await strangers.ServiceProvider.GetRequiredService<IOperationSender>()
            .SendAsync<Guarded.Command, string>(new Guarded.Command(), Ct);
        var served = await holders.ServiceProvider.GetRequiredService<IOperationSender>()
            .SendAsync<Guarded.Command, string>(new Guarded.Command(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        served.Value.Should().Be("guarded ran");
        stages.Seen.Count(static entry => entry == "handler Guarded").Should().Be(1);
    }

    [Fact]
    public async Task Spec0088_FR011_TheOperationSender_InsideAnApplicationCall_StillChecksTheScopesUser() {
        await using var host = Start(out _, out _);
        await using var scope = host.CreateDispatchScope(Caller(Stranger));
        using var call = ApplicationCall.Begin();

        var refused = await scope.ServiceProvider.GetRequiredService<IOperationSender>()
            .SendAsync<Guarded.Command, string>(new Guarded.Command(), Ct);
        var sent = await scope.ServiceProvider.GetRequiredService<IHandlerSender>()
            .SendAsync<Guarded.Command, string>(new Guarded.Command(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        sent.Value.Should().Be("guarded ran");
    }

    internal static ServiceProvider Start(out WayInStages stages, out RecordingAuditTrail audit) {
        return Services(out stages, out audit).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static ServiceCollection Services(out WayInStages stages, out RecordingAuditTrail audit) {
        stages = new WayInStages();
        audit = new RecordingAuditTrail();
        var services = new ServiceCollection();
        services.AddLogging()
            .AddSingleton(stages)
            .AddSingleton<IAuditTrail>(audit)
            .AddElarionAuditing()
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization()
            .AddElarionHandlerSender()
            .AddElarionOperationSender();
        WayInTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        return services;
    }

    private static ServiceLifetime Lifetime(IServiceCollection services, Type serviceType) {
        return services.Single(descriptor => descriptor.ServiceType == serviceType && !descriptor.IsKeyedService).Lifetime;
    }

    internal static DispatchScopeContext Caller(ClaimsPrincipal user) {
        var context = new DispatchScopeContext();
        context.Set(user);
        return context;
    }

    internal static ClaimsPrincipal User(string id, params string[] permissions) {
        var claims = new List<Claim> { new("sub", id) };
        claims.AddRange(permissions.Select(static permission => new Claim("permission", permission)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    internal sealed class RecordingAuditTrail : IAuditTrail {
        private readonly ConcurrentQueue<AuditRecord> _records = new();

        public IReadOnlyList<AuditRecord> Records => [.. _records];

        public ValueTask<AuditRecordDurability> RecordAsync(Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
            _records.Enqueue(buildRecord());
            return ValueTask.FromResult(AuditRecordDurability.Durable);
        }

        public ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
            _records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }
}
