using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Diagnostics;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization;
using Elarion.Tests.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Elarion.Pipeline;
using Elarion.Diagnostics;

namespace Elarion.Tests.Authorization;

public sealed class AuthorizationDecoratorTests {
    private static AuthorizationDecorator<GuardedCommand, Result<string>> Decorate(
        Type handlerType,
        ICurrentUser user,
        string? operationPermission = null,
        IEnumerable<NamedAuthorizationPolicy>? policies = null,
        AuthorizationOptions? options = null,
        IHandler<GuardedCommand, Result<string>>? inner = null) {
        inner ??= new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            user, policies ?? [], new StubResourceAuthorizer(), options ?? new AuthorizationOptions(),
            NullLogger<ClaimsAuthorizer>.Instance);
        return new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(handlerType, typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            operationPermission);
    }

    private static AuthorizationDecorator<GuardedCommand, Result<string>> DecorateWithGlobalRules(
        Type handlerType,
        ICurrentUser user,
        IEnumerable<IGlobalAuthorizationRule> globalRules,
        string? operationPermission = null) {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            user, [], new StubResourceAuthorizer(), new AuthorizationOptions(),
            NullLogger<ClaimsAuthorizer>.Instance, globalRules);
        return new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(handlerType, typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            operationPermission);
    }

    private static AuthorizationDecorator<GuardedCommand, Result<string>> DecorateWithResource(
        ICurrentUser user,
        IResourceAuthorizer resourceAuthorizer) {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            user, [], resourceAuthorizer, new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance);
        return new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            null,
            [
                new ResourceRequirementBinding<GuardedCommand>(
                    typeof(string), ResourceOperation.Update, static command => command.Id)
            ]);
    }

    [Fact]
    public async Task RequireResource_ResolvesIdFromRequest_AndDeniesWhenAuthorizerDenies() {
        var resourceAuthorizer = new StubResourceAuthorizer(false);
        var decorator = DecorateWithResource(new FakeCurrentUser { IsAuthenticated = true }, resourceAuthorizer);

        var result = await decorator.HandleAsync(new GuardedCommand(42), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        resourceAuthorizer.Calls.Should().ContainSingle();
        resourceAuthorizer.Calls[0].ResourceId.Should().Be(42);
        resourceAuthorizer.Calls[0].Operation.Should().Be(ResourceOperation.Update);
        resourceAuthorizer.Calls[0].ResourceType.Should().Be(typeof(string));
    }

    [Fact]
    public async Task RequireResource_DenyAsNotFound_AnswersLikeAMissingResource() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            new FakeCurrentUser { IsAuthenticated = true }, [], new StubResourceAuthorizer(false),
            new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance);
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            null,
            [
                new ResourceRequirementBinding<GuardedCommand>(
                    typeof(Contact), ResourceOperation.Read, static command => command.Id,
                    denyAs: ResourceDenial.NotFound)
            ]);

        var result = await decorator.HandleAsync(new GuardedCommand(3), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        result.Error.Code.Should().Be(ErrorCodes.NotFound);
        result.Error.Message.Should().Be(new AuthorizationOptions().ResourceNotFoundMessage);
        inner.WasInvoked.Should().BeFalse();
    }

    [Fact]
    public async Task RequireResource_AllowsWhenAuthorizerAllows() {
        var decorator = DecorateWithResource(
            new FakeCurrentUser { IsAuthenticated = true }, new StubResourceAuthorizer(true));

        var result = await decorator.HandleAsync(new GuardedCommand(7), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task RequireResource_UnauthenticatedReturnsUnauthorized_WithoutCallingResourceAuthorizer() {
        var resourceAuthorizer = new StubResourceAuthorizer(true);
        var decorator = DecorateWithResource(new FakeCurrentUser { IsAuthenticated = false }, resourceAuthorizer);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Unauthorized);
        resourceAuthorizer.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task RequireResource_PassesFullNameDiscriminatorByDefault() {
        var resourceAuthorizer = new StubResourceAuthorizer(true);
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            new FakeCurrentUser { IsAuthenticated = true }, [], resourceAuthorizer,
            new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance);
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            null,
            [
                new ResourceRequirementBinding<GuardedCommand>(
                    typeof(Contact), ResourceOperation.Read, static command => command.Id)
            ]);

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        resourceAuthorizer.Calls[0].ResourceTypeName.Should().Be(typeof(Contact).FullName);
    }

    [Fact]
    public async Task RequireResource_PassesExplicitDiscriminatorOverride() {
        var resourceAuthorizer = new StubResourceAuthorizer(true);
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            new FakeCurrentUser { IsAuthenticated = true }, [], resourceAuthorizer,
            new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance);
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            null,
            [
                new ResourceRequirementBinding<GuardedCommand>(
                    typeof(Contact), ResourceOperation.Read, static command => command.Id, "Contact")
            ]);

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        resourceAuthorizer.Calls[0].ResourceTypeName.Should().Be("Contact");
    }

    [Fact]
    public async Task ForbidsWhenRequiredPermissionMissing() {
        var user = new FakeCurrentUser { IsAuthenticated = true };
        var decorator = Decorate(typeof(RequirePermissionHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task AllowsWhenRequiredPermissionPresent() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "tenants.write")] };
        var decorator = Decorate(typeof(RequirePermissionHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("ok");
    }

    [Fact]
    public async Task UnauthenticatedYieldsUnauthorizedNotForbidden() {
        var user = new FakeCurrentUser { IsAuthenticated = false };
        var decorator = Decorate(typeof(RequirePermissionHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Unauthorized);
    }

    [Fact]
    public async Task Denial_TagsHandlerSpanAndRecordsDeniedMetric() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        using var handlerActivity = new Activity("handle").Start();
        var user = new FakeCurrentUser { IsAuthenticated = true };
        var decorator = Decorate(typeof(RequirePermissionHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        handlerActivity.GetTagItem("elarion.authorization.outcome").Should().Be("forbidden");
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(RequirePermissionHandler)) &&
            m.HasTag("elarion.authorization.outcome", "forbidden"));
    }

    [Fact]
    public async Task UnauthenticatedDenial_RecordsUnauthorizedOutcome() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        var decorator = Decorate(typeof(RequirePermissionHandler), new FakeCurrentUser { IsAuthenticated = false });

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(RequirePermissionHandler)) &&
            m.HasTag("elarion.authorization.outcome", "unauthorized"));
    }

    [Fact]
    public async Task GlobalRuleDenial_ShortCircuitsTheHandler_AndTagsOutcomeLikeAnyOtherDenial() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        using var handlerActivity = new Activity("handle").Start();
        var calls = new List<string>();
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new ClaimsAuthorizer(
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "tenants.write")] },
            [], new StubResourceAuthorizer(), new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance,
            [new RecordingGlobalRule(AppError.Forbidden("Workspace suspended."), calls, "rule")]);
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(RequirePermissionHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        // The declared permission is satisfied — only the global rule denies, and the handler never runs.
        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        result.Error.Message.Should().Be("Workspace suspended.");
        inner.WasInvoked.Should().BeFalse();
        handlerActivity.GetTagItem("elarion.authorization.outcome").Should().Be("forbidden");
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(RequirePermissionHandler)) &&
            m.HasTag("elarion.authorization.outcome", "forbidden"));
    }

    [Fact]
    public async Task GlobalRuleDenial_TagsTheRulesOwnOutcomeKind_NotForbidden() {
        // A rule that hides a resource answers NotFound; reporting that as "forbidden" would make the metric
        // lie about what the caller received. ErrorKind is a closed enum, so cardinality stays bounded.
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        using var handlerActivity = new Activity("handle").Start();
        var calls = new List<string>();
        var decorator = DecorateWithGlobalRules(
            typeof(RequirePermissionHandler),
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "tenants.write")] },
            [new RecordingGlobalRule(AppError.NotFound("Not found."), calls, "rule")]);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        handlerActivity.GetTagItem("elarion.authorization.outcome").Should().Be("not_found");
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(RequirePermissionHandler)) &&
            m.HasTag("elarion.authorization.outcome", "not_found"));
    }

    [Fact]
    public async Task GlobalRule_SeesTheGuardedHandlerAndItsAttributes() {
        // A rule that keys off a handler marker reads it from the handler being authorized, not from a second
        // registry of handler types.
        var calls = new List<string>();
        var rule = new RecordingGlobalRule(null, calls, "rule");
        var decorator = DecorateWithGlobalRules(
            typeof(RequirePermissionHandler),
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "tenants.write")] },
            [rule]);

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        rule.LastContext!.HandlerType.Should().Be(typeof(RequirePermissionHandler));
        rule.LastContext.GetHandlerAttribute<RequirePermissionAttribute>()!.Permission.Should().Be("tenants.write");
        rule.LastContext.GetHandlerAttribute<AllowAnonymousAttribute>().Should().BeNull();
    }

    [Fact]
    public async Task GlobalRulePasses_HandlerRuns() {
        var calls = new List<string>();
        var decorator = DecorateWithGlobalRules(
            typeof(NoAttributesHandler),
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "guarded.run")] },
            [new RecordingGlobalRule(null, calls, "rule")],
            "guarded.run");

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        calls.Should().Equal("rule");
    }

    [Fact]
    public async Task MultiplePermissionsAreAnded() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "a.read")] };
        var decorator = Decorate(typeof(RequireBothPermissionsHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task RequireClaimMatchesAnyAllowedValue() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("scope", "write")] };
        var decorator = Decorate(typeof(RequireClaimOrHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task AllowAnonymousWinsOverRequirePermission() {
        var user = new FakeCurrentUser { IsAuthenticated = false };
        var decorator = Decorate(typeof(AnonymousWinsHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task PolicyAndRoleBothRequired() {
        var authorized = new FakeCurrentUser {
            IsAuthenticated = true, Roles = ["Admin"], Claims = [("age", "30")]
        };
        var policy = new AtLeast21Policy();
        var decorator = Decorate(
            typeof(PolicyAndRoleHandler), authorized, policies: [new NamedAuthorizationPolicy("AtLeast21", policy)]);

        var allowed = await decorator.HandleAsync(new GuardedCommand(7), TestContext.Current.CancellationToken);

        allowed.IsSuccess.Should().BeTrue();
        // The policy receives the handler request as its resource.
        policy.LastResource.Should().BeOfType<GuardedCommand>().Which.Id.Should().Be(7);

        // Missing the role => forbidden even though the policy passes.
        var missingRole = new FakeCurrentUser { IsAuthenticated = true, Claims = [("age", "30")] };
        var deniedDecorator = Decorate(
            typeof(PolicyAndRoleHandler), missingRole,
            policies: [new NamedAuthorizationPolicy("AtLeast21", new AtLeast21Policy())]);
        var denied = await deniedDecorator.HandleAsync(new GuardedCommand(7), TestContext.Current.CancellationToken);
        denied.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task OperationPermission_RefusesAnAnonymousCaller() {
        var decorator = Decorate(typeof(NoAttributesHandler), new FakeCurrentUser(), "guarded.run");

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Unauthorized);
    }

    [Fact]
    public async Task OperationPermission_RefusesASignedInCallerWithoutTheGrant() {
        // Fails closed: being signed in is not enough, and no grant means no permission.
        var decorator = Decorate(
            typeof(NoAttributesHandler), new FakeCurrentUser { IsAuthenticated = true }, "guarded.run");

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task OperationPermission_AdmitsACallerWhoseRoleIsGrantedIt() {
        var options = new AuthorizationOptions().GrantAll("admin");
        var decorator = Decorate(
            typeof(NoAttributesHandler), new FakeCurrentUser { IsAuthenticated = true, Roles = ["admin"] },
            "guarded.run", options: options);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task OperationPermission_AdmitsACallerWithThePermissionClaim() {
        var decorator = Decorate(
            typeof(NoAttributesHandler),
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "guarded.run")] },
            "guarded.run");

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task OperationPermission_AndADeclaredRequirement_AreSkippedForAnApplicationCall() {
        // Inside an admitted operation, an event consumer or a job, the application acts: a handler it calls in
        // process is not asked who may call it, neither its operation permission nor what it declares (ADR-0245).
        var anonymous = new FakeCurrentUser();
        using (ApplicationCall.Begin()) {
            var implicitOnly = await Decorate(typeof(NoAttributesHandler), anonymous, "guarded.run")
                .HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);
            implicitOnly.IsSuccess.Should().BeTrue();

            var declared = await Decorate(typeof(RequirePermissionHandler), anonymous)
                .HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);
            declared.IsSuccess.Should().BeTrue();
        }

        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task AnAdmittedCall_RunsItsHandlerAsAnApplicationCall() {
        var inner = new ApplicationCallProbe();
        var decorator = Decorate(
            typeof(NoAttributesHandler),
            new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", "guarded.run")] },
            "guarded.run", inner: inner);

        ApplicationCall.IsActive.Should().BeFalse();
        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        inner.SawApplicationCall.Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task ARefusedCall_NeverReachesTheHandler() {
        var inner = new ApplicationCallProbe();
        var decorator = Decorate(typeof(NoAttributesHandler), new FakeCurrentUser(), "guarded.run", inner: inner);

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        inner.SawApplicationCall.Should().BeNull();
    }

    [Fact]
    public async Task ApplicationCallDecorator_MarksTheCallForTheHandlersItCalls() {
        var inner = new ApplicationCallProbe();
        var decorator = new ApplicationCallDecorator<GuardedCommand, Result<string>>(inner);

        await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        inner.SawApplicationCall.Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    private sealed class ApplicationCallProbe : IHandler<GuardedCommand, Result<string>> {
        public bool? SawApplicationCall { get; private set; }

        public ValueTask<Result<string>> HandleAsync(GuardedCommand request, CancellationToken ct) {
            SawApplicationCall = ApplicationCall.IsActive;
            return ValueTask.FromResult(Result<string>.Success("ok"));
        }
    }

    [Fact]
    public async Task GuardFiresEvenWhenDecoratorIsOutermost() {
        // The decorator reads requirements from HandlerMetadata (the true handler type), not inner.GetType().
        // Here `inner` is an unrelated stub — simulating the decorator sitting OUTERMOST, where inner is the
        // next decorator. The guard must still fire (the fail-open footgun that HandlerMetadata exists to prevent).
        var user = new FakeCurrentUser { IsAuthenticated = true };
        var decorator = Decorate(typeof(RequirePermissionHandler), user);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }
    // A decorator built by hand on a handler that declares nothing, with no operation permission and no resource rule,
    // has nothing to decide. The generator never builds one; built by hand, it must not admit everyone (spec 0086,
    // FR-044).
    [Fact]
    public async Task Spec0086_FR044_ADecoratorWithNothingToDecide_RefusesTheCaller_AndNeverAsksTheAuthorizer() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var authorizer = new CountingAuthorizer();
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner, new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        result.Error.Message.Should().Be(new AuthorizationOptions().ForbiddenMessageFormat);
        inner.WasInvoked.Should().BeFalse();
        authorizer.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Spec0086_FR044_AStreamDecoratorWithNothingToDecide_RefusesTheCallerBeforeTheStreamStarts() {
        var authorizer = new CountingAuthorizer();
        var started = false;
        var decorator = new StreamAuthorizationDecorator<GuardedCommand, string>(
            new StartProbe(() => started = true),
            new StreamHandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(string)),
            authorizer);

        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        started.Should().BeFalse();
        authorizer.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Spec0086_FR044_ADecoratorWithNothingToDecide_FR022_StillRunsInsideAnApplicationCall() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner, new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)),
            new CountingAuthorizer());

        using var call = ApplicationCall.Begin();
        var result = await decorator.HandleAsync(new GuardedCommand(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("who may call is not asked of a call the application makes");
    }

    private sealed class CountingAuthorizer : IAuthorizer {
        public int Calls { get; private set; }

        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            Calls++;
            return ValueTask.FromResult<AppError?>(null);
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            Calls++;
            return ValueTask.FromResult<AppError?>(null);
        }
    }

    private sealed class StartProbe(Action started) : IStreamHandler<GuardedCommand, string> {
        public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(GuardedCommand request, CancellationToken ct) {
            started();
            return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(AsyncEnumerable.Empty<string>()));
        }
    }
}
