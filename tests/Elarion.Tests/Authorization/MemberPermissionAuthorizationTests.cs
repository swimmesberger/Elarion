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
/// Member-scoped permissions (<c>[RequirePermissionFor]</c>, spec 0008) through the authorization decorators and
/// <see cref="ClaimsAuthorizer"/>, with the bindings written as the generator emits them.
/// </summary>
public sealed class MemberPermissionAuthorizationTests {
    private static readonly MemberPermissionBinding<RecordQuery> KindBinding = new(
        "Kind",
        static request => request.Kind switch {
            RecordKind.Property => "properties.read",
            RecordKind.Tenant => "tenants.read",
            _ => null
        });

    private static readonly MemberPermissionBinding<RecordQuery> KindOrSettingsBinding = new(
        "Kind",
        KindBinding.PermissionSelector,
        ["settings.read"]);

    [Fact]
    public async Task CallerHoldingTheKindsPermission_RunsTheHandler() {
        var (decorator, inner) = Decorate(typeof(MemberScopedHandler), Holding("properties.read"), KindBinding);

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        inner.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task CallerHoldingAnotherKindsPermission_IsForbidden() {
        var (decorator, inner) = Decorate(typeof(MemberScopedHandler), Holding("properties.read"), KindBinding);

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Tenant), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        inner.WasInvoked.Should().BeFalse();
    }

    [Fact]
    public async Task CallerHoldingAnAnyOfPermission_RunsTheHandlerForEveryKind() {
        var (decorator, _) = Decorate(typeof(MemberScopedHandler), Holding("settings.read"), KindOrSettingsBinding);

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Tenant), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task UnauthenticatedCaller_IsUnauthorized() {
        var (decorator, inner) = Decorate(typeof(MemberScopedHandler), new FakeCurrentUser(), KindBinding);

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Unauthorized);
        inner.WasInvoked.Should().BeFalse();
    }

    [Fact]
    public async Task AValueTheEnumDoesNotDeclare_IsForbiddenWithoutAnAnyOfPermission() {
        var (decorator, _) = Decorate(typeof(MemberScopedHandler),
            Holding("properties.read", "tenants.read"), KindBinding);

        var result = await decorator.HandleAsync(new RecordQuery((RecordKind)99), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task AValueTheEnumDoesNotDeclare_RunsWithAnAnyOfPermission() {
        var (decorator, _) = Decorate(typeof(MemberScopedHandler), Holding("settings.read"), KindOrSettingsBinding);

        var result = await decorator.HandleAsync(new RecordQuery((RecordKind)99), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task MemberScopedAndStaticPermissions_MustBothHold() {
        var (decorator, _) = Decorate(typeof(MemberScopedAndNotesHandler), Holding("properties.read"), KindBinding);

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task AHandlerWiredWithoutItsBinding_DeniesInsteadOfSkippingTheRequirement() {
        var (decorator, inner) = Decorate(typeof(MemberScopedHandler), Holding("properties.read", "tenants.read"));

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        inner.WasInvoked.Should().BeFalse();
    }

    [Fact]
    public async Task AHandlerWiredWithoutItsBinding_AnswersAnUnauthenticatedCallerUnauthorized() {
        var (decorator, _) = Decorate(typeof(MemberScopedHandler), new FakeCurrentUser());

        var result = await decorator.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.Unauthorized);
    }

    [Fact]
    public async Task TheGateIgnoresMemberScopedPermissions_BecauseTheyReadThePayload() {
        var authorizer = CreateAuthorizer(Holding());
        var requirements = new AuthorizationRequirements(false, false, [], [], [], [], []) {
            MemberPermissions = [new MemberPermissionRequirement("Kind", "properties.read", [])]
        };

        (await authorizer.AuthorizeGateAsync(requirements, TestContext.Current.CancellationToken)).Should().BeNull();
        (await authorizer.AuthorizeAsync(requirements, null, TestContext.Current.CancellationToken))!.Kind
            .Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public void MemberPermissions_ReadAsEmptyOnADefaultValue_AndCountForHasAny() {
        default(AuthorizationRequirements).MemberPermissions.Should().BeEmpty();
        new AuthorizationRequirements(false, false, [], [], [], [], []) {
            MemberPermissions = [new MemberPermissionRequirement("Kind", null, ["settings.read"])]
        }.HasAny.Should().BeTrue();
    }

    [Fact]
    public void Permissions_ListTheMembersPermissionFirst_ThenTheAlternatives() {
        new MemberPermissionRequirement("Kind", "tenants.read", ["settings.read"]).Permissions
            .Should().Equal("tenants.read", "settings.read");
        new MemberPermissionRequirement("Kind", null, ["settings.read"]).Permissions.Should().Equal("settings.read");
    }

    [Fact]
    public async Task AStreamWithAMemberScopedPermission_IsRefusedBeforeItStarts() {
        var steps = new List<string>();
        var stream = new StreamAuthorizationDecorator<RecordQuery, int>(
            new RecordStream(steps),
            new StreamHandlerMetadata(typeof(MemberScopedStream), typeof(RecordQuery), typeof(int)),
            CreateAuthorizer(Holding("properties.read")),
            memberPermissionBindings: [KindBinding]);

        var denied = await stream.HandleAsync(new RecordQuery(RecordKind.Tenant), TestContext.Current.CancellationToken);
        var allowed = await stream.HandleAsync(new RecordQuery(RecordKind.Property),
            TestContext.Current.CancellationToken);

        denied.Error.Kind.Should().Be(ErrorKind.Forbidden);
        allowed.IsSuccess.Should().BeTrue();
        steps.Should().Equal("started");
    }

    private static (AuthorizationDecorator<RecordQuery, Result<string>> Decorator,
        StubInnerHandler<RecordQuery, Result<string>> Inner) Decorate(
            Type handlerType, ICurrentUser user, params MemberPermissionBinding<RecordQuery>[] bindings) {
        var inner = new StubInnerHandler<RecordQuery, Result<string>>(Result<string>.Success("ok"));
        var decorator = new AuthorizationDecorator<RecordQuery, Result<string>>(
            inner,
            new HandlerMetadata(handlerType, typeof(RecordQuery), typeof(Result<string>)),
            CreateAuthorizer(user),
            memberPermissionBindings: bindings.Length == 0 ? null : bindings);
        return (decorator, inner);
    }

    private static ClaimsAuthorizer CreateAuthorizer(ICurrentUser user) {
        return new ClaimsAuthorizer(user, [], new StubResourceAuthorizer(), new AuthorizationOptions(),
            NullLogger<ClaimsAuthorizer>.Instance);
    }

    private static FakeCurrentUser Holding(params string[] permissions) {
        return new FakeCurrentUser {
            IsAuthenticated = true, Claims = [.. permissions.Select(static permission => ("permission", permission))]
        };
    }

    internal enum RecordKind {
        [PermissionResource("properties")] Property,
        [PermissionResource("tenants")] Tenant
    }

    internal sealed record RecordQuery(RecordKind Kind);

    [RequirePermissionFor(nameof(RecordQuery.Kind), Verbs.Read)]
    private sealed class MemberScopedHandler;

    [RequirePermissionFor(nameof(RecordQuery.Kind), Verbs.Read)]
    [RequirePermission("notes", Verbs.Read)]
    private sealed class MemberScopedAndNotesHandler;

    [RequirePermissionFor(nameof(RecordQuery.Kind), Verbs.Read)]
    private sealed class MemberScopedStream;

    private sealed class RecordStream(List<string> steps) : IStreamHandler<RecordQuery, int> {
        public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(RecordQuery request, CancellationToken ct) {
            steps.Add("started");
            return ValueTask.FromResult(Result<IAsyncEnumerable<int>>.Success(Empty()));
        }

        private static async IAsyncEnumerable<int> Empty() {
            await Task.Yield();
            yield break;
        }
    }
}
