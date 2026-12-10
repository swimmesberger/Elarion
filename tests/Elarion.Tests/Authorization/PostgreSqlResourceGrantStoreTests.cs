using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The resource-grants store and the grants point check, written once against the SQL session (ADR-0145), on real
/// PostgreSQL in both hosts they must work in unchanged. The table comes from the store's migration stream.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlResourceGrantStoreTests(PostgreSqlResourceGrantFixture fixture)
    : IClassFixture<PostgreSqlResourceGrantFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task GrantListRevoke_RoundTrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using var scope = host.CreateScope();
        var store = scope.Get<IResourceGrantStore>();
        var byRole = ReadGrant(resourceId, ResourcePrincipal.Role("Caretaker"));
        var byUser = new ResourceGrant("Contact", resourceId, ResourcePrincipal.User("user-7"), ResourceOperation.Update);

        await store.GrantAsync(byRole, Ct);
        await store.GrantAsync(byUser, Ct);

        (await store.GetGrantsAsync("Contact", resourceId, Ct)).Should().BeEquivalentTo([byRole, byUser]);
        await store.RevokeAsync(byRole, Ct);
        await store.RevokeAsync(byRole, Ct);
        (await store.GetGrantsAsync("Contact", resourceId, Ct)).Should().Equal(byUser);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AGrant_RolledBackWithTheUnitOfWork_PersistsNothing(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(resourceId, Ct);
            await scope.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId), Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await using var verify = host.CreateScope();
        (await verify.Get<IResourceGrantStore>().GetGrantsAsync("Contact", resourceId, Ct)).Should().BeEmpty();
        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(0);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ARevocation_RolledBackWithTheUnitOfWork_KeepsTheGrant(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using (var seed = host.CreateScope()) {
            await seed.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId), Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IResourceGrantStore>().RevokeAsync(ReadGrant(resourceId), Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await using var verify = host.CreateScope();
        (await verify.Get<IResourceGrantStore>().GetGrantsAsync("Contact", resourceId, Ct)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ADuplicateGrantInTheUnitOfWork_DoesNotAbortItsCommit(StoreHost kind) {
        // ON CONFLICT DO NOTHING: a duplicate is a no-op, never a unique violation that would abort the transaction
        // and fail the commit of the business row written beside it.
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using (var seed = host.CreateScope()) {
            await seed.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId), Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(resourceId, Ct);
            await scope.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId), Ct);
            await unitOfWork.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(resourceId)).Should().Be(1);
        await using var verify = host.CreateScope();
        (await verify.Get<IResourceGrantStore>().GetGrantsAsync("Contact", resourceId, Ct)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ThePointCheck_MatchesTheUserOrARoleForTheOperation(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var byRole = NewId();
        var byUser = NewId();
        await using var scope = host.CreateScope();
        var store = scope.Get<IResourceGrantStore>();
        await store.GrantAsync(ReadGrant(byRole, ResourcePrincipal.Role("Caretaker")), Ct);
        await store.GrantAsync(ReadGrant(byUser, ResourcePrincipal.User("user-7")), Ct);
        var authorizer = scope.Get<IResourceAuthorizer>();
        var member = User("someone", "Caretaker");
        var owner = User("user-7");
        var outsider = User("user-8", "Other");

        (await authorizer.AuthorizeResourceAsync(Check(member, byRole), Ct)).Should().BeTrue();
        (await authorizer.AuthorizeResourceAsync(Check(owner, byUser), Ct)).Should().BeTrue();
        (await authorizer.AuthorizeResourceAsync(Check(outsider, byRole), Ct)).Should().BeFalse();
        (await authorizer.AuthorizeResourceAsync(Check(outsider, byUser), Ct)).Should().BeFalse();
        (await authorizer.AuthorizeResourceAsync(Check(owner, byRole), Ct)).Should().BeFalse();
        (await authorizer.AuthorizeResourceAsync(Check(member, byRole, ResourceOperation.Update), Ct))
            .Should().BeFalse();
        (await authorizer.AuthorizeResourceAsync(Check(User("user-9", "caretaker"), byRole), Ct))
            .Should().BeFalse("role names match case-sensitively");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ThePointCheck_DeniesAnonymousCallersAndChecksWithoutAnId(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using var scope = host.CreateScope();
        await scope.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId, ResourcePrincipal.User("user-1")), Ct);
        var authorizer = scope.Get<IResourceAuthorizer>();

        var anonymous = new FakeCurrentUser { IsAuthenticated = false, UserId = "user-1" };
        (await authorizer.AuthorizeResourceAsync(Check(anonymous, resourceId), Ct)).Should().BeFalse();
        (await authorizer.AuthorizeResourceAsync(
                new ResourceAuthorizationContext(User("user-1"), typeof(object), "Contact", ResourceOperation.Read, null),
                Ct))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ThePointCheck_SeesAShareWrittenEarlierInTheSameUnitOfWork(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var resourceId = NewId();
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

        await scope.Get<IResourceGrantStore>().GrantAsync(ReadGrant(resourceId, ResourcePrincipal.User("user-1")), Ct);

        (await scope.Get<IResourceAuthorizer>().AuthorizeResourceAsync(Check(User("user-1"), resourceId), Ct))
            .Should().BeTrue();
        await unitOfWork.RollbackAsync(Ct);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ThePointCheck_ComparesANumericIdInItsInvariantForm(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var member = User(NewId());
        await scope.Get<IResourceGrantStore>().GrantAsync(
            new ResourceGrant("Ledger", "-7", ResourcePrincipal.User(member.UserId), ResourceOperation.Read), Ct);

        // A culture whose negative sign is not '-': the id must still be compared in its invariant form.
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try {
            (await scope.Get<IResourceAuthorizer>().AuthorizeResourceAsync(
                    new ResourceAuthorizationContext(member, typeof(object), "Ledger", ResourceOperation.Read, -7), Ct))
                .Should().BeTrue();
        }
        finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ATypeWithItsOwnCheck_IsAnsweredByThatCheck(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var check = new StubResourceAuthorizer(allow: false);
        await using var peer = fixture.CreatePeer(host,
            services => services.AddKeyedScoped<IResourceAuthorizer>(typeof(Dossier), (_, _) => check));
        var resourceId = NewId();
        await using var scope = peer.CreateScope();
        await scope.Get<IResourceGrantStore>().GrantAsync(
            new ResourceGrant("Dossier", resourceId, ResourcePrincipal.User("user-1"), ResourceOperation.Read), Ct);

        var allowed = await scope.Get<IResourceAuthorizer>().AuthorizeResourceAsync(
            new ResourceAuthorizationContext(User("user-1"), typeof(Dossier), "Dossier", ResourceOperation.Read,
                resourceId),
            Ct);

        allowed.Should().BeFalse("the type's own check decides, not the grants");
        check.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task TheTable_HasThePublishedNamesKeyAndPrincipalIndex() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        var columns = await host.ScalarAsync<string>(
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns "
            + "WHERE table_name = 'elarion_resource_grants'");
        var indexes = await host.ScalarAsync<string>(
            "SELECT string_agg(indexname, ',' ORDER BY indexname) FROM pg_indexes "
            + "WHERE tablename = 'elarion_resource_grants'");

        columns.Should().Be("operation,principal_id,principal_kind,resource_id,resource_type");
        indexes.Should().Be("PK_elarion_resource_grants,ix_elarion_resource_grants_principal");
    }

    private static ResourceGrant ReadGrant(string resourceId, ResourcePrincipal? principal = null) {
        return new ResourceGrant("Contact", resourceId, principal ?? ResourcePrincipal.Role("Caretaker"),
            ResourceOperation.Read);
    }

    private static ResourceAuthorizationContext Check(FakeCurrentUser user, string resourceId,
        ResourceOperation? operation = null) {
        return new ResourceAuthorizationContext(user, typeof(object), "Contact", operation ?? ResourceOperation.Read,
            resourceId);
    }

    private static FakeCurrentUser User(string userId, params string[] roles) {
        return new FakeCurrentUser { IsAuthenticated = true, UserId = userId, Roles = roles };
    }

    private static string NewId() {
        return Guid.CreateVersion7().ToString();
    }

    private sealed class Dossier;
}

/// <summary>The resource-grants store on the shared store fixture: its table created by the store's migration stream.</summary>
public sealed class PostgreSqlResourceGrantFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlResourceGrants();
    }
}
