using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization;
using Elarion.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, FR-021 to FR-023, FR-026 and FR-027 (ADR-0245, points 4 and 5): who may call is checked where a caller
/// enters and never when the application sends the handler in process, inside an application call; a resource rule
/// (<c>[RequireResource]</c>) holds on every call, against the user of the scope. The decorators and the authorizer are
/// the ones the generator wires.
/// </summary>
public sealed class InProcessAuthorizationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<Type, string?> CallerRequirements() {
        return new TheoryData<Type, string?> {
            { typeof(NoAttributesHandler), "guarded.run" },
            { typeof(RequirePermissionHandler), null },
            { typeof(RequireRoleHandler), null },
            { typeof(RequireClaimOrHandler), null },
            { typeof(PolicyAndRoleHandler), null },
            { typeof(RequireAuthenticatedHandler), null }
        };
    }

    [Theory]
    [MemberData(nameof(CallerRequirements))]
    public async Task Spec0086_FR022_InsideAnApplicationCall_WhoMayCallIsNotAsked_WithoutAUser(
        Type handlerType, string? operationPermission) {
        var policy = new AtLeast21Policy();
        var decorator = Decorate(handlerType, new FakeCurrentUser(), operationPermission, policy: policy);

        Result<string> answer;
        using (ApplicationCall.Begin())
            answer = await decorator.HandleAsync(new GuardedCommand(1), Ct);

        answer.Value.Should().Be("ok");
        policy.LastResource.Should().BeNull("a policy says who may call, and the application is no caller");
    }

    [Theory]
    [MemberData(nameof(CallerRequirements))]
    public async Task Spec0086_FR022_InsideAnApplicationCall_WhoMayCallIsNotAsked_ForAUserWhoLacksIt(
        Type handlerType, string? operationPermission) {
        var decorator = Decorate(handlerType, new FakeCurrentUser { IsAuthenticated = true, Claims = [("age", "12")] },
            operationPermission);

        Result<string> answer;
        using (ApplicationCall.Begin())
            answer = await decorator.HandleAsync(new GuardedCommand(1), Ct);

        answer.Value.Should().Be("ok");
    }

    [Theory]
    [MemberData(nameof(CallerRequirements))]
    public async Task Spec0086_FR021_ACallerWhoLacksARequirement_IsForbidden(
        Type handlerType, string? operationPermission) {
        var decorator = Decorate(handlerType, new FakeCurrentUser { IsAuthenticated = true, Claims = [("age", "12")] },
            operationPermission);

        var refused = await decorator.HandleAsync(new GuardedCommand(1), Ct);

        // An authenticated caller who lacks a requirement is forbidden; [RequireAuthenticated] alone admits them.
        if (handlerType == typeof(RequireAuthenticatedHandler))
            refused.Value.Should().Be("ok");
        else
            refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Spec0086_FR022_AGlobalRuleThatRefusesEveryone_RunsForACaller_AndNotInProcess() {
        var calls = new List<string>();
        var rule = new RecordingGlobalRule(AppError.Forbidden("Locked down."), calls, "lockdown");
        var user = new FakeCurrentUser {
            IsAuthenticated = true, UserId = OwnerResourceAuthorizer.Owner, Claims = [("permission", "guarded.run")]
        };

        var caller = await Decorate(typeof(NoAttributesHandler), user, "guarded.run", rules: [rule])
            .HandleAsync(new GuardedCommand(1), Ct);
        caller.Error!.Message.Should().Be("Locked down.");
        calls.Should().Equal("lockdown");

        calls.Clear();
        Result<string> inProcess;
        using (ApplicationCall.Begin())
            inProcess = await DecorateWithResource(typeof(NoAttributesHandler), user, new OwnerResourceAuthorizer(),
                    rules: [rule])
                .HandleAsync(new GuardedCommand(1), Ct);

        inProcess.Value.Should().Be("ok");
        calls.Should().BeEmpty("a global rule concerns a caller, also when the handler has a resource rule");
    }

    [Fact]
    public async Task Spec0086_FR022_ThePermissionCeiling_CutsACaller_AndNotACallTheApplicationMakes() {
        // A caller cut to a ceiling passes only an operation a permission admits; a resource rule alone does not.
        var ceilingCaller = new FakeCurrentUser {
            IsAuthenticated = true, UserId = OwnerResourceAuthorizer.Owner,
            Claims = [(PermissionCeiling.ClaimType, "ledger.read")]
        };

        var caller = await DecorateWithResource(typeof(NoAttributesHandler), ceilingCaller, new OwnerResourceAuthorizer())
            .HandleAsync(new GuardedCommand(1), Ct);
        Result<string> inProcess;
        using (ApplicationCall.Begin())
            inProcess = await DecorateWithResource(typeof(NoAttributesHandler), ceilingCaller,
                    new OwnerResourceAuthorizer())
                .HandleAsync(new GuardedCommand(1), Ct);

        caller.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        inProcess.Value.Should().Be("ok");
    }

    [Theory]
    [InlineData(OwnerResourceAuthorizer.Owner, true, null)]
    [InlineData("someone-else", true, ErrorKind.Forbidden)]
    [InlineData(OwnerResourceAuthorizer.Owner, false, ErrorKind.Unauthorized)]
    public async Task Spec0086_FR026_FR027_InsideAnApplicationCall_AResourceRule_IsCheckedAgainstTheUserOfTheScope(
        string userId, bool authenticated, ErrorKind? refusal) {
        var resources = new OwnerResourceAuthorizer();
        // The handler says who may call as well; only the resource rule holds in process.
        var decorator = DecorateWithResource(typeof(RequireRoleHandler),
            new FakeCurrentUser { IsAuthenticated = authenticated, UserId = userId }, resources);

        Result<string> answer;
        using (ApplicationCall.Begin())
            answer = await decorator.HandleAsync(new GuardedCommand(7), Ct);

        if (refusal is null)
            answer.Value.Should().Be("ok");
        else
            answer.Error!.Kind.Should().Be(refusal.Value);
        resources.Calls.Should().HaveCount(authenticated ? 1 : 0, "a scope without a user is refused before the check");
    }

    [Fact]
    public async Task Spec0086_FR026_AResourceRuleDeniedAsNotFound_AnswersSoInProcess_AsForACaller() {
        var user = new FakeCurrentUser { IsAuthenticated = true, UserId = "someone-else" };

        var caller = await DecorateWithResource(typeof(NoAttributesHandler), user, new OwnerResourceAuthorizer(),
            denyAs: ResourceDenial.NotFound).HandleAsync(new GuardedCommand(7), Ct);
        Result<string> inProcess;
        using (ApplicationCall.Begin())
            inProcess = await DecorateWithResource(typeof(NoAttributesHandler), user, new OwnerResourceAuthorizer(),
                denyAs: ResourceDenial.NotFound).HandleAsync(new GuardedCommand(7), Ct);

        caller.Error!.Kind.Should().Be(ErrorKind.NotFound);
        inProcess.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Spec0086_FR022_FR026_InProcess_TheAuthorizerSeesTheResourceRulesOnly_MarkedInProcess() {
        var authorizer = new RecordingAuthorizer();
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok")),
            new HandlerMetadata(typeof(PolicyAndRoleHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            "guarded.run",
            [ResourceBinding()]);

        using (ApplicationCall.Begin())
            await decorator.HandleAsync(new GuardedCommand(7), Ct);

        var seen = authorizer.Seen.Should().ContainSingle().Which;
        seen.InProcess.Should().BeTrue();
        seen.HandlerType.Should().Be(typeof(PolicyAndRoleHandler));
        seen.Resources.Should().ContainSingle().Which.ResourceId.Should().Be(7);
        seen.RequireAuthenticated.Should().BeFalse();
        seen.AllowAnonymous.Should().BeFalse();
        seen.Permissions.Should().BeEmpty();
        seen.Roles.Should().BeEmpty();
        seen.Claims.Should().BeEmpty();
        seen.Policies.Should().BeEmpty();
        seen.MemberPermissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0086_FR021_ForACaller_TheAuthorizerSeesEverything_TogetherWithTheResourceRules() {
        var authorizer = new RecordingAuthorizer();
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok")),
            new HandlerMetadata(typeof(PolicyAndRoleHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer,
            null,
            [ResourceBinding()]);

        await decorator.HandleAsync(new GuardedCommand(7), Ct);

        var seen = authorizer.Seen.Should().ContainSingle().Which;
        seen.InProcess.Should().BeFalse();
        seen.Roles.Should().Equal("Admin");
        seen.Policies.Should().Equal("AtLeast21");
        seen.Resources.Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0086_FR022_InProcess_AHandlerWithoutAResourceRule_NeverCallsTheAuthorizer() {
        var authorizer = new RecordingAuthorizer();
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var decorator = new AuthorizationDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(RequireRoleHandler), typeof(GuardedCommand), typeof(Result<string>)),
            authorizer);

        using (ApplicationCall.Begin())
            await decorator.HandleAsync(new GuardedCommand(1), Ct);

        authorizer.Seen.Should().BeEmpty();
        inner.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0086_FR014_FR026_AHandlerThatIsNoOperation_WithAResourceRule_IsGuardedFirst_ThenChecked() {
        var resources = new OwnerResourceAuthorizer();
        var authorization = DecorateWithResource(typeof(NoAttributesHandler),
            new FakeCurrentUser { IsAuthenticated = true, UserId = "someone-else" }, resources);
        // The generator's order for a handler that is no operation: the guard outside its resource rules.
        var pipeline = new ApplicationCallGuardDecorator<GuardedCommand, Result<string>>(
            authorization,
            new HandlerMetadata(typeof(NoAttributesHandler), typeof(GuardedCommand), typeof(Result<string>)));

        var outside = await pipeline.HandleAsync(new GuardedCommand(7), Ct);
        outside.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        resources.Calls.Should().BeEmpty("the guard refuses before the record is looked at");

        Result<string> inside;
        using (ApplicationCall.Begin())
            inside = await pipeline.HandleAsync(new GuardedCommand(7), Ct);

        inside.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        resources.Calls.Should().ContainSingle().Which.ResourceId.Should().Be(7);
    }

    [Fact]
    public async Task Spec0086_FR022_AStreamOperation_InsideAnApplicationCall_IsNotAskedWhoMayCall() {
        var authorizer = Authorizer(new FakeCurrentUser(), new OwnerResourceAuthorizer());
        var stream = new StreamAuthorizationDecorator<GuardedCommand, int>(
            new CountingStream(),
            new StreamHandlerMetadata(typeof(RequireRoleHandler), typeof(GuardedCommand), typeof(int)),
            authorizer);

        var caller = await stream.HandleAsync(new GuardedCommand(1), Ct);
        Result<IAsyncEnumerable<int>> inProcess;
        using (ApplicationCall.Begin())
            inProcess = await stream.HandleAsync(new GuardedCommand(1), Ct);

        caller.Error!.Kind.Should().Be(ErrorKind.Unauthorized);
        (await Collect(inProcess.Value!)).Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(OwnerResourceAuthorizer.Owner, true, null)]
    [InlineData("someone-else", true, ErrorKind.Forbidden)]
    [InlineData(OwnerResourceAuthorizer.Owner, false, ErrorKind.Unauthorized)]
    public async Task Spec0086_FR026_FR027_AStreamsResourceRule_IsCheckedInProcess_AgainstTheUserOfTheScope(
        string userId, bool authenticated, ErrorKind? refusal) {
        var recording = new RecordingAuthorizer(Authorizer(
            new FakeCurrentUser { IsAuthenticated = authenticated, UserId = userId }, new OwnerResourceAuthorizer()));
        var stream = new StreamAuthorizationDecorator<GuardedCommand, int>(
            new CountingStream(),
            new StreamHandlerMetadata(typeof(RequireRoleHandler), typeof(GuardedCommand), typeof(int)),
            recording,
            null,
            [ResourceBinding()]);

        Result<IAsyncEnumerable<int>> started;
        using (ApplicationCall.Begin())
            started = await stream.HandleAsync(new GuardedCommand(7), Ct);

        if (refusal is null)
            (await Collect(started.Value!)).Should().Equal(1, 2);
        else
            started.Error!.Kind.Should().Be(refusal.Value);
        var seen = recording.Seen.Should().ContainSingle().Which;
        seen.InProcess.Should().BeTrue();
        seen.Roles.Should().BeEmpty();
        seen.Resources.Should().ContainSingle();
    }

    private static AuthorizationDecorator<GuardedCommand, Result<string>> Decorate(
        Type handlerType, ICurrentUser user, string? operationPermission, AtLeast21Policy? policy = null,
        IEnumerable<IGlobalAuthorizationRule>? rules = null) {
        return new AuthorizationDecorator<GuardedCommand, Result<string>>(
            new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok")),
            new HandlerMetadata(handlerType, typeof(GuardedCommand), typeof(Result<string>)),
            Authorizer(user, new OwnerResourceAuthorizer(), policy, rules),
            operationPermission);
    }

    private static AuthorizationDecorator<GuardedCommand, Result<string>> DecorateWithResource(
        Type handlerType, ICurrentUser user, IResourceAuthorizer resources,
        IEnumerable<IGlobalAuthorizationRule>? rules = null, ResourceDenial denyAs = ResourceDenial.Forbidden) {
        return new AuthorizationDecorator<GuardedCommand, Result<string>>(
            new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok")),
            new HandlerMetadata(handlerType, typeof(GuardedCommand), typeof(Result<string>)),
            Authorizer(user, resources, rules: rules),
            null,
            [ResourceBinding(denyAs)]);
    }

    private static ResourceRequirementBinding<GuardedCommand> ResourceBinding(
        ResourceDenial denyAs = ResourceDenial.Forbidden) {
        return new ResourceRequirementBinding<GuardedCommand>(
            typeof(Note), ResourceOperation.Update, static command => command.Id, denyAs: denyAs);
    }

    private static ClaimsAuthorizer Authorizer(ICurrentUser user, IResourceAuthorizer resources,
        AtLeast21Policy? policy = null, IEnumerable<IGlobalAuthorizationRule>? rules = null) {
        return new ClaimsAuthorizer(
            user, [new NamedAuthorizationPolicy("AtLeast21", policy ?? new AtLeast21Policy())], resources,
            new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance, rules);
    }

    private static async Task<List<int>> Collect(IAsyncEnumerable<int> items) {
        var collected = new List<int>();
        await foreach (var item in items.WithCancellation(Ct))
            collected.Add(item);

        return collected;
    }

    private sealed record Note;

    /// <summary>The resource rule of a list query asked about one record: only its owner may touch it.</summary>
    private sealed class OwnerResourceAuthorizer : IResourceAuthorizer {
        public const string Owner = "owner";

        public List<ResourceAuthorizationContext> Calls { get; } = [];

        public ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
            Calls.Add(context);
            return ValueTask.FromResult(context.User.UserId == Owner);
        }
    }

    /// <summary>Records what it is asked, and answers as the inner authorizer does (or admits).</summary>
    private sealed class RecordingAuthorizer(IAuthorizer? inner = null) : IAuthorizer {
        public List<AuthorizationRequirements> Seen { get; } = [];

        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            Seen.Add(requirements);
            return inner?.AuthorizeAsync(requirements, resource, ct) ?? ValueTask.FromResult<AppError?>(null);
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            return inner?.AuthorizeGateAsync(requirements, ct) ?? ValueTask.FromResult<AppError?>(null);
        }
    }

    private sealed class CountingStream : IStreamHandler<GuardedCommand, int> {
        public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(GuardedCommand request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<int>>.Success(Items(ct)));
        }

        private static async IAsyncEnumerable<int> Items([EnumeratorCancellation] CancellationToken ct) {
            yield return 1;
            await Task.Yield();
            yield return 2;
        }
    }
}
