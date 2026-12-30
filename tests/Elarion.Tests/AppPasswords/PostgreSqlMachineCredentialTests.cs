using AwesomeAssertions;
using Elarion.AppPasswords;
using Elarion.AppPasswords.PostgreSql;
using Elarion.Migrations;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// Service accounts and rotations on real PostgreSQL (spec 0094), in both hosts the store must work in, and what only a
/// database can show: rotations, creations and deletions that race on several nodes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlMachineCredentialTests(PostgreSqlAppPasswordFixture fixture)
    : IClassFixture<PostgreSqlAppPasswordFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR001_FR002_AServiceAccount_RoundTrips_AndItsNameIsUniqueIgnoringCase(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var accounts = scope.Get<IServiceAccounts>();

        var created = (await accounts.CreateAsync(new ServiceAccountDetails {
            Name = "web-deploy", Description = "Deploys the site", Roles = ["deployer", "reader"],
        }, Ct)).Value;
        var other = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "Backup" }, Ct)).Value;

        var found = (await accounts.FindAsync(created.Id, Ct))!;
        found.Name.Should().Be("web-deploy");
        found.Description.Should().Be("Deploys the site");
        found.Roles.Should().Equal("deployer", "reader");
        found.CreatedAt.Should().BeCloseTo(created.CreatedAt, TimeSpan.FromMilliseconds(1));
        (await accounts.ListAsync(Ct)).Select(static account => account.Name).Should().Equal("Backup", "web-deploy");
        (await accounts.FindAsync(other.Id, Ct))!.Roles.Should().BeEmpty();

        (await accounts.CreateAsync(new ServiceAccountDetails { Name = "Web-Deploy" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NameTaken);
        (await accounts.UpdateAsync(other.Id, new ServiceAccountDetails { Name = "WEB-DEPLOY" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NameTaken);
        (await accounts.UpdateAsync(Guid.CreateVersion7(), new ServiceAccountDetails { Name = "x" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NotFound);

        await accounts.DisableAsync(created.Id, Ct);
        var disabledAt = (await accounts.FindAsync(created.Id, Ct))!.DisabledAt;
        disabledAt.Should().NotBeNull();
        await accounts.DisableAsync(created.Id, Ct);
        var updated = (await accounts.UpdateAsync(created.Id,
            new ServiceAccountDetails { Name = "Web-Deploy", Roles = ["reader"] }, Ct)).Value;
        updated.Name.Should().Be("Web-Deploy");
        updated.Description.Should().BeNull();
        updated.Roles.Should().Equal("reader");
        updated.DisabledAt.Should().Be(disabledAt);
        await accounts.EnableAsync(created.Id, Ct);
        (await accounts.FindAsync(created.Id, Ct))!.DisabledAt.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR003_FR005_FR006_AServiceAccountsAppPassword_FollowsItsAccount(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var (accounts, appPasswords) = (scope.Get<IServiceAccounts>(), scope.Get<IAppPasswords>());
        var account = await CreateAccountAsync(accounts, "robot");
        var owner = AppPasswordOwner.ServiceAccount(account.Id);
        var issued = (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;
        // A person whose user id is the account's id is another owner.
        var person = (await appPasswords.CreateAsync(account.Id.ToString(), "Phone", AppPasswordScope.Dav, Ct)).Value;

        var match = await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        match!.PrincipalKind.Should().Be(AppPasswordPrincipalKind.ServiceAccount);
        match.UserId.Should().Be(account.Id.ToString());
        match.ServiceAccount!.Name.Should().Be(account.Name);
        match.ServiceAccount.Roles.Should().Equal("robot");
        (await appPasswords.ListAsync(owner, Ct)).Should().ContainSingle()
            .Which.PrincipalKind.Should().Be(AppPasswordPrincipalKind.ServiceAccount);
        (await appPasswords.RevokeAsync(account.Id.ToString(), issued.Password.Id, Ct)).IsSuccess.Should().BeFalse();

        await accounts.DisableAsync(account.Id, Ct);
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(person.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        await accounts.EnableAsync(account.Id, Ct);
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();

        (await accounts.DeleteAsync(account.Id, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAsync(owner, Ct)).Should().BeEmpty();
        (await appPasswords.ListAsync(account.Id.ToString(), Ct)).Should().ContainSingle();
        (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NotFound);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR009_AllAppPasswords_AreListedInPagesAndByKind_AndRevokedById(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var account = await CreateAccountAsync(scope.Get<IServiceAccounts>());
        var phone = (await appPasswords.CreateAsync("user-1", "Phone", AppPasswordScope.Dav, Ct)).Value;
        await appPasswords.CreateAsync("user-2", "Tablet", AppPasswordScope.Dav, Ct);
        await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI", AppPasswordScope.Dav,
            cancellationToken: Ct);

        var first = await appPasswords.ListAllAsync(new AppPasswordQuery { Limit = 2 }, Ct);
        var second = await appPasswords.ListAllAsync(new AppPasswordQuery { Limit = 2, After = first[^1].Id }, Ct);

        first.Should().HaveCount(2);
        first.Concat(second).Select(static password => password.Name).Should().BeEquivalentTo("Phone", "Tablet", "CI");
        (await appPasswords.ListAllAsync(new AppPasswordQuery { PrincipalKind = AppPasswordPrincipalKind.ServiceAccount }, Ct))
            .Select(static password => password.Name).Should().Equal("CI");
        (await appPasswords.ListAllAsync(
                new AppPasswordQuery { PrincipalKind = AppPasswordPrincipalKind.User, After = Guid.Empty }, Ct))
            .Should().HaveCount(2);
        (await appPasswords.RevokeAnyAsync(phone.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(phone.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.RevokeAnyAsync(phone.Password.Id, Ct)).Error.Code.Should().Be(AppPasswordErrorCodes.NotFound);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, true)]
    [InlineData(StoreHost.Sql, false)]
    public async Task Spec0094_FR010_FR017_ARotation_KeepsTheOldSecretForTheOverlap(StoreHost kind, bool ofServiceAccount) {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        await using var host = fixture.CreatePeer(await fixture.GetHostAsync(kind),
            services => services.AddSingleton<TimeProvider>(time));
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var owner = ofServiceAccount
            ? AppPasswordOwner.ServiceAccount((await CreateAccountAsync(scope.Get<IServiceAccounts>())).Id)
            : NewUser();
        var first = (await appPasswords.CreateAsync(owner, "Fleet", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddDays(90) }, Ct)).Value;
        time.Advance(TimeSpan.FromDays(10));

        var second = (await appPasswords.RotateAsync(owner, first.Password.Id, cancellationToken: Ct)).Value;
        var firstEnds = time.GetUtcNow().AddHours(24);
        time.Advance(TimeSpan.FromHours(1));
        (await appPasswords.VerifyAsync(first.Secret, AppPasswordScope.Dav, Ct))!.ReplacedAt
            .Should().Be(firstEnds.AddHours(-24));
        var third = (await appPasswords.RotateAsync(owner, second.Password.Id, cancellationToken: Ct)).Value;

        (await appPasswords.RotateAsync(owner, second.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.AlreadyReplaced);
        var listed = await appPasswords.ListAsync(owner, Ct);
        listed.Select(static password => password.Id)
            .Should().Equal(first.Password.Id, second.Password.Id, third.Password.Id);
        listed.Select(static password => password.ReplacedById)
            .Should().Equal(third.Password.Id, third.Password.Id, null);
        listed.Select(static password => password.ExpiresAt).Should()
            .Equal(firstEnds, firstEnds.AddHours(1), time.GetUtcNow().AddDays(90));
        listed[0].LastUsedAt.Should().Be(time.GetUtcNow());
        listed[1].LastUsedAt.Should().BeNull();
        third.Replaced.Should().Be(listed[1]);

        time.Advance(TimeSpan.FromHours(23));
        (await appPasswords.VerifyAsync(first.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(second.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        (await appPasswords.RevokeAsync(owner, third.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(second.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAsync(owner, Ct)).Should().BeEmpty("the expired one named the revoked one too");
    }

    [Fact]
    public async Task Spec0094_FR010_AnExpiredAppPassword_IsRotated_AndMakesRoomForItsSuccessor() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        await using var host = fixture.CreatePeer(await fixture.GetHostAsync(StoreHost.Sql),
            services => services.AddSingleton<TimeProvider>(time));
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var owner = NewUser();
        var old = (await appPasswords.CreateAsync(owner, "30 days", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddDays(30) }, Ct)).Value;
        time.Advance(TimeSpan.FromDays(31));

        var issued = (await appPasswords.RotateAsync(owner, old.Password.Id, cancellationToken: Ct)).Value;

        issued.Replaced.Should().BeNull();
        (await appPasswords.ListAsync(owner, Ct)).Should().Equal(issued.Password);
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        (await appPasswords.VerifyAsync(old.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR012_ARotationWithoutAnOverlap_DeletesTheWholeLine(StoreHost kind) {
        await using var scope = (await fixture.GetHostAsync(kind)).CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var user = NewUser();
        var first = (await appPasswords.CreateAsync(user, "Fleet", AppPasswordScope.Dav, cancellationToken: Ct)).Value;
        var second = (await appPasswords.RotateAsync(user, first.Password.Id, cancellationToken: Ct)).Value;

        var third = (await appPasswords.RotateAsync(user, second.Password.Id,
            new AppPasswordRotateOptions { Overlap = TimeSpan.Zero }, Ct)).Value;

        (await appPasswords.VerifyAsync(first.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.VerifyAsync(second.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAsync(user, Ct)).Should().ContainSingle().Which.Id.Should().Be(third.Password.Id);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR014_OfConcurrentRotationsOnTwoNodes_ExactlyOneSucceeds(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var peer = fixture.CreatePeer(host);
        var user = NewUser();
        await using var setup = host.CreateScope();
        var issued = (await setup.Get<IAppPasswords>()
            .CreateAsync(user, "Fleet", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async index => {
            await using var scope = (index % 2 == 0 ? host : peer).CreateScope();
            return await scope.Get<IAppPasswords>().RotateAsync(user, issued.Password.Id, cancellationToken: Ct);
        }));

        results.Count(static result => result.IsSuccess).Should().Be(1);
        results.Where(static result => !result.IsSuccess).Should()
            .OnlyContain(static result => result.Error.Code == AppPasswordErrorCodes.AlreadyReplaced);
        (await setup.Get<IAppPasswords>().ListAsync(user, Ct)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR015_ReplacedOnes_HaveACapOfTheirOwn(StoreHost kind) {
        await using var host = fixture.CreatePeer(await fixture.GetHostAsync(kind),
            static services => services.Configure<AppPasswordOptions>(static options => options.MaxPerUser = 1));
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var user = NewUser();
        var first = (await appPasswords.CreateAsync(user, "Fleet", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        var second = (await appPasswords.RotateAsync(user, first.Password.Id, cancellationToken: Ct)).Value;

        (await appPasswords.RotateAsync(user, second.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);
        (await appPasswords.CreateAsync(user, "Other", AppPasswordScope.Dav, cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);
        (await appPasswords.VerifyAsync(first.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
        (await appPasswords.VerifyAsync(second.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0094_FR004_FR006_DeletingAnAccount_WhileItsAppPasswordsAreCreatedRotatedAndRevoked_LeavesNone(
        StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var peer = fixture.CreatePeer(host);
        for (var round = 0; round < 5; round++) {
            await using var setup = host.CreateScope();
            var accounts = setup.Get<IServiceAccounts>();
            var owner = AppPasswordOwner.ServiceAccount((await CreateAccountAsync(accounts)).Id);
            var issued = (await setup.Get<IAppPasswords>()
                .CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

            var writes = Enumerable.Range(0, 9).Select(async index => {
                await using var scope = (index % 2 == 0 ? host : peer).CreateScope();
                var appPasswords = scope.Get<IAppPasswords>();
                return (index % 3) switch {
                    0 => (await appPasswords.CreateAsync(owner, $"{index}", AppPasswordScope.Dav, cancellationToken: Ct)) is
                        { IsSuccess: false } failed ? failed.Error.Code : null,
                    1 => (await appPasswords.RotateAsync(owner, issued.Password.Id, cancellationToken: Ct)) is
                        { IsSuccess: false } failed ? failed.Error.Code : null,
                    _ => (await appPasswords.RevokeAsync(owner, issued.Password.Id, Ct)) is
                        { IsSuccess: false } failed ? failed.Error.Code : null,
                };
            });
            var delete = accounts.DeleteAsync(Guid.Parse(owner.Id), Ct).AsTask();
            var codes = await Task.WhenAll(writes);

            (await delete).IsSuccess.Should().BeTrue();
            codes.Should().OnlyContain(static code => code == null || code == ServiceAccountErrorCodes.NotFound
                || code == AppPasswordErrorCodes.NotFound || code == AppPasswordErrorCodes.AlreadyReplaced,
                "a write that loses the race is answered, never failed by the database");
            (await setup.Get<IAppPasswords>().ListAsync(owner, Ct)).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0167_FR001_FR002_PermissionsAndTheRefusal_RoundTrip_AndAnUpdateReplacesThem(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var accounts = scope.Get<IServiceAccounts>();
        var details = new ServiceAccountDetails {
            Name = "Complaints", Permissions = ["mail.read", "drafts.write"], AllowsAppPasswords = false,
        };

        var agent = (await accounts.CreateAsync(details, Ct)).Value;
        var plain = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;

        var found = (await accounts.FindAsync(agent.Id, Ct))!;
        found.Permissions.Should().Equal("mail.read", "drafts.write");
        found.AllowsAppPasswords.Should().BeFalse();
        (await accounts.FindAsync(plain.Id, Ct))!.Should().BeEquivalentTo(
            new { Permissions = Array.Empty<string>(), AllowsAppPasswords = true });

        var updated = (await accounts.UpdateAsync(agent.Id,
            details with { Permissions = ["mail.read"], AllowsAppPasswords = true }, Ct)).Value;
        updated.Permissions.Should().Equal("mail.read");
        updated.AllowsAppPasswords.Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0167_FR002_AnAccountThatRefusesAppPasswords_GetsNone_AndTheOnesItOwnsStopWorking(StoreHost kind) {
        await using var scope = (await fixture.GetHostAsync(kind)).CreateScope();
        var (accounts, appPasswords) = (scope.Get<IServiceAccounts>(), scope.Get<IAppPasswords>());
        var account = await CreateAccountAsync(accounts);
        var owner = AppPasswordOwner.ServiceAccount(account.Id);
        var issued = (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        await accounts.UpdateAsync(account.Id, new ServiceAccountDetails { Name = account.Name, AllowsAppPasswords = false }, Ct);

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.CreateAsync(owner, "Other", AppPasswordScope.Dav, cancellationToken: Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.AppPasswordsRefused);
        (await appPasswords.RotateAsync(owner, issued.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.AppPasswordsRefused);
        (await appPasswords.RotateAsync(owner, Guid.CreateVersion7(), cancellationToken: Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.NotFound);
        (await appPasswords.RevokeAsync(owner, issued.Password.Id, Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0167_FR001_FR002_AnAccountOfAnEarlierVersion_KeepsWorkingAfterTheUpgrade() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var id = Guid.CreateVersion7();
        // The table as version 4 of the stream left it, with one account and its app password.
        await using (var connection = new NpgsqlConnection(host.ConnectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                """
                ALTER TABLE elarion_service_accounts DROP COLUMN permissions, DROP COLUMN allows_app_passwords, DROP COLUMN version;
                DELETE FROM elarion_app_passwords_schema_history WHERE version IN ('5', '6');
                """, connection);
            await command.ExecuteNonQueryAsync(Ct);
            command.CommandText =
                "INSERT INTO elarion_service_accounts (id, name, roles, created_at) VALUES ($1, 'build', '{robot}', now())";
            command.Parameters.Add(new NpgsqlParameter { Value = id });
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using var upgraded = fixture.CreatePeer(host);
        await upgraded.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        await using var scope = upgraded.CreateScope();
        var accounts = scope.Get<IServiceAccounts>();
        (await accounts.FindAsync(id, Ct))!.Should().BeEquivalentTo(new {
            Name = "build", Roles = new[] { "robot" }, Permissions = Array.Empty<string>(), AllowsAppPasswords = true, Version = 1L,
        });
        (await scope.Get<IAppPasswords>().CreateAsync(AppPasswordOwner.ServiceAccount(id), "CI", AppPasswordScope.Dav,
            cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        (await accounts.CreateAsync(new ServiceAccountDetails { Name = "Build" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NameTaken);
    }

    [Fact]
    public async Task Spec0168_FR008_OfManyUpdatesOnOneVersion_OneIsStored() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var scope = host.CreateScope();
        var accounts = scope.Get<IServiceAccounts>();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "agent" }, Ct)).Value;
        account.Version.Should().Be(1);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => accounts.UpdateAsync(account.Id, account.Version,
            new ServiceAccountDetails { Name = $"agent {i}" }, Ct).AsTask()));

        var stored = results.Should().ContainSingle(static result => result.IsSuccess).Which.Value;
        results.Where(static result => !result.IsSuccess).Should().HaveCount(7)
            .And.OnlyContain(static result => result.Error.Code == ServiceAccountErrorCodes.Changed);
        (await accounts.FindAsync(account.Id, Ct))!.Should().BeEquivalentTo(new { stored.Name, Version = 2L });
        (await accounts.UpdateAsync(Guid.CreateVersion7(), 1, new ServiceAccountDetails { Name = "x" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NotFound);
        // Without a version the last one wins, as before; disabling counts once, and so does enabling.
        await accounts.UpdateAsync(account.Id, new ServiceAccountDetails { Name = "agent" }, Ct);
        await accounts.DisableAsync(account.Id, Ct);
        await accounts.DisableAsync(account.Id, Ct);
        (await accounts.FindAsync(account.Id, Ct))!.Version.Should().Be(4);
        await accounts.EnableAsync(account.Id, Ct);
        await accounts.EnableAsync(account.Id, Ct);
        (await accounts.FindAsync(account.Id, Ct))!.Version.Should().Be(5);
    }

    [Fact]
    public void Spec0094_APersonsLock_IsTheOneEarlierVersionsTake() {
        // Nodes of two versions run side by side during an upgrade, and both count under this lock.
        PostgreSqlAppPasswordStore.OwnerLockKey(AppPasswordOwner.User("user-1")).Should().Be("elarion.app_passwords:user-1");

        var id = Guid.CreateVersion7();
        PostgreSqlAppPasswordStore.OwnerLockKey(AppPasswordOwner.ServiceAccount(id)).Should()
            .NotBe(PostgreSqlAppPasswordStore.OwnerLockKey(AppPasswordOwner.User(id.ToString())));
    }

    private static async Task<ServiceAccount> CreateAccountAsync(IServiceAccounts accounts, params string[] roles) {
        return (await accounts.CreateAsync(
            new ServiceAccountDetails { Name = $"build-{Guid.CreateVersion7():N}", Roles = roles }, Ct)).Value;
    }

    private static AppPasswordOwner NewUser() {
        return AppPasswordOwner.User(Guid.CreateVersion7().ToString());
    }
}
