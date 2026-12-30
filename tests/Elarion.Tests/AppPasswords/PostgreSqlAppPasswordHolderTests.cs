using AwesomeAssertions;
using Elarion.AppPasswords;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>The holder of an app password on real PostgreSQL (spec 0107), in both hosts the store must work in.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAppPasswordHolderTests(PostgreSqlAppPasswordFixture fixture)
    : IClassFixture<PostgreSqlAppPasswordFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task Spec0107_FR003_FR004_FR008_TheHolder_IsStored_Matched_Listed_AndCarriedOver(StoreHost kind,
        bool ofServiceAccount) {
        await using var scope = (await fixture.GetHostAsync(kind)).CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var owner = ofServiceAccount
            ? AppPasswordOwner.ServiceAccount((await scope.Get<IServiceAccounts>().CreateAsync(
                new ServiceAccountDetails { Name = $"build-{Guid.CreateVersion7():N}" }, Ct)).Value.Id)
            : NewUser();
        var holder = new AppPasswordHolder(new string('k', 64), new string('~', 256));

        var issued = await CreateAsync(appPasswords, owner, holder);
        var successor = (await appPasswords.RotateAsync(owner, issued.Password.Id, cancellationToken: Ct)).Value;

        foreach (var secret in new[] { issued.Secret, successor.Secret }) {
            var match = await appPasswords.VerifyAsync(secret, AppPasswordScope.Dav, Ct);
            match!.Holder.Should().Be(holder);
            match.UserId.Should().Be(owner.Id);
            match.PrincipalKind.Should().Be(owner.Kind);
        }

        (await appPasswords.ListAsync(owner, Ct)).Select(static password => password.Holder).Should().Equal(holder, holder);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0107_FR009_FR010_FR011_AHolder_IsListedAndRevoked_ByOwnerAndWhoeverOwns(StoreHost kind) {
        await using var scope = (await fixture.GetHostAsync(kind)).CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var (me, other) = (NewUser(), NewUser());
        var session = NewSession();
        var mine = await CreateAsync(appPasswords, me, session);
        var successor = (await appPasswords.RotateAsync(me, mine.Password.Id, cancellationToken: Ct)).Value;
        var theirs = await CreateAsync(appPasswords, other, session);
        var elsewhere = await CreateAsync(appPasswords, me, NewSession());
        var sameIdOtherKind = await CreateAsync(appPasswords, me, new AppPasswordHolder("build-job", session.Id));
        var byHand = await CreateAsync(appPasswords, me, null);

        (await appPasswords.ListAllAsync(new AppPasswordQuery { Holder = session }, Ct))
            .Select(static password => password.Id).Should()
            .BeEquivalentTo([mine.Password.Id, successor.Password.Id, theirs.Password.Id]);
        var ofKind = await appPasswords.ListAllAsync(
            new AppPasswordQuery { HolderKind = "build-job", Limit = AppPasswordQuery.MaxLimit }, Ct);
        ofKind.Should().Contain(password => password.Id == sameIdOtherKind.Password.Id)
            .And.OnlyContain(static password => password.Holder!.Kind == "build-job");

        (await appPasswords.RevokeAllAsync(me, session, Ct)).Should().Be(2);
        (await appPasswords.VerifyAsync(mine.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(theirs.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        await CreateAsync(appPasswords, me, session);
        (await appPasswords.RevokeAnyAsync(session, Ct)).Should().Be(2);
        (await appPasswords.RevokeAnyAsync(session, Ct)).Should().Be(0);

        (await appPasswords.ListAsync(me, Ct)).Select(static password => password.Id).Should()
            .BeEquivalentTo([elsewhere.Password.Id, sameIdOtherKind.Password.Id, byHand.Password.Id]);
        (await appPasswords.ListAsync(other, Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0107_FR012_TheTwoCaps_CountApart_AlsoForConcurrentCreationsOnTwoNodes(StoreHost kind) {
        static void Caps(IServiceCollection services) {
            services.Configure<AppPasswordOptions>(static options => {
                options.MaxPerUser = 1;
                options.MaxHeldPerUser = 3;
            });
        }

        var host = await fixture.GetHostAsync(kind);
        await using var first = fixture.CreatePeer(host, Caps);
        await using var second = fixture.CreatePeer(host, Caps);
        var user = NewUser();

        var held = await Task.WhenAll(Enumerable.Range(0, 10).Select(async index => {
            await using var scope = (index % 2 == 0 ? first : second).CreateScope();
            return await scope.Get<IAppPasswords>().CreateAsync(user, $"{index}", AppPasswordScope.Dav,
                new AppPasswordCreateOptions { Holder = NewSession() }, Ct);
        }));

        held.Count(static result => result.IsSuccess).Should().Be(3);
        await using var after = first.CreateScope();
        var appPasswords = after.Get<IAppPasswords>();
        var byHand = await CreateAsync(appPasswords, user, null);
        (await appPasswords.CreateAsync(user, "x", AppPasswordScope.Dav, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);
        var one = held.First(static result => result.IsSuccess).Value;
        (await appPasswords.RotateAsync(user, one.Password.Id, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.RotateAsync(user, byHand.Password.Id, cancellationToken: Ct)).IsSuccess
            .Should().BeTrue("the replaced one of the session does not count toward the cap of 1");
    }

    [Theory]
    [InlineData("Not A Kind", "8f3a")]
    [InlineData("agent-session", "a b")]
    public async Task Spec0107_FR007_AStoredHolderThatCannotBeRead_NeverVerifies(string holderKind, string holderId) {
        await using var scope = (await fixture.GetHostAsync(StoreHost.Sql)).CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var owner = NewUser();
        var issued = await CreateAsync(appPasswords, owner, NewSession());
        var id = issued.Password.Id;
        await using (var session = await scope.Get<ISqlOwnStoreDatabase>().OpenSessionAsync(Ct))
            await session.ExecuteAsync(
                $"UPDATE elarion_app_passwords SET holder_kind = {holderKind}, holder_id = {holderId} WHERE id = {id}", Ct);

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();

        (await appPasswords.RevokeAsync(owner, id, Ct)).IsSuccess.Should().BeTrue("it can still be deleted");
    }

    private static async Task<AppPasswordIssued> CreateAsync(IAppPasswords appPasswords, AppPasswordOwner owner,
        AppPasswordHolder? holder) {
        return (await appPasswords.CreateAsync(owner, "x", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { Holder = holder }, Ct)).Value;
    }

    private static AppPasswordOwner NewUser() {
        return AppPasswordOwner.User(Guid.CreateVersion7().ToString());
    }

    private static AppPasswordHolder NewSession() {
        return new AppPasswordHolder("agent-session", Guid.CreateVersion7().ToString());
    }
}
