using AwesomeAssertions;
using Elarion.AppPasswords;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// Service accounts without HTTP (spec 0094, FR-001 to FR-006 and FR-009), over the in-memory store.
/// <c>PostgreSqlMachineCredentialTests</c> holds the durable store to the same rules.
/// </summary>
public sealed class ServiceAccountTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0094_FR001_AServiceAccount_IsCreatedFoundChangedAndListedByName() {
        var (accounts, _, time) = Create();
        var created = (await accounts.CreateAsync(new ServiceAccountDetails {
            Name = "web-deploy", Description = "Deploys the site", Roles = ["deployer", "reader", "deployer"],
        }, Ct)).Value;
        await accounts.CreateAsync(new ServiceAccountDetails { Name = "Backup" }, Ct);

        created.Roles.Should().Equal("deployer", "reader");
        created.CreatedAt.Should().Be(time.GetUtcNow());
        created.DisabledAt.Should().BeNull();
        (await accounts.FindAsync(created.Id, Ct)).Should().BeEquivalentTo(created);
        (await accounts.ListAsync(Ct)).Select(static account => account.Name).Should().Equal("Backup", "web-deploy");

        await accounts.DisableAsync(created.Id, Ct);
        var updated = (await accounts.UpdateAsync(created.Id,
            new ServiceAccountDetails { Name = "Web-Deploy", Roles = ["reader"] }, Ct)).Value;

        updated.Name.Should().Be("Web-Deploy", "an account may change the case of its own name");
        updated.Description.Should().BeNull();
        updated.Roles.Should().Equal("reader");
        updated.CreatedAt.Should().Be(created.CreatedAt);
        updated.DisabledAt.Should().Be(time.GetUtcNow(), "changing an account does not enable it");
    }

    [Fact]
    public async Task Spec0094_FR002_ANameIsTakenOnce_IgnoringCase_AndAnUnknownIdIsNotFound() {
        var (accounts, _, _) = Create();
        await accounts.CreateAsync(new ServiceAccountDetails { Name = "build-server" }, Ct);
        var other = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "other" }, Ct)).Value;
        var taken = new ServiceAccountDetails { Name = "Build-Server" };
        var unknown = Guid.CreateVersion7();

        (await accounts.CreateAsync(taken, Ct)).Error.Code.Should().Be(ServiceAccountErrorCodes.NameTaken);
        (await accounts.UpdateAsync(other.Id, taken, Ct)).Error.Code.Should().Be(ServiceAccountErrorCodes.NameTaken);
        (await accounts.UpdateAsync(unknown, new ServiceAccountDetails { Name = "x" }, Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.NotFound);
        (await accounts.DisableAsync(unknown, Ct)).Error.Code.Should().Be(ServiceAccountErrorCodes.NotFound);
        (await accounts.EnableAsync(unknown, Ct)).Error.Code.Should().Be(ServiceAccountErrorCodes.NotFound);
        (await accounts.DeleteAsync(unknown, Ct)).Error.Code.Should().Be(ServiceAccountErrorCodes.NotFound);
        (await accounts.FindAsync(unknown, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0094_FR001_DetailsOutOfRange_AreRefused() {
        var (accounts, _, _) = Create();
        ServiceAccountDetails[] invalid = [
            new() { Name = " " },
            new() { Name = new string('n', ServiceAccountDetails.MaxNameLength + 1) },
            new() { Name = "a", Description = new string('d', ServiceAccountDetails.MaxDescriptionLength + 1) },
            new() { Name = "a", Roles = [""] },
            new() { Name = "a", Roles = [new string('r', ServiceAccountDetails.MaxRoleLength + 1)] },
            new() { Name = "a", Roles = [.. Enumerable.Range(0, ServiceAccountDetails.MaxRoles + 1).Select(static i => $"r{i}")] },
        ];

        foreach (var details in invalid) {
            var create = async () => await accounts.CreateAsync(details, Ct);
            await create.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task Spec0094_FR003_AnAppPasswordSaysWhoOwnsIt_AndAPersonWithTheSameIdIsAnotherOwner() {
        var (accounts, appPasswords, _) = Create();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build", Roles = ["robot"] }, Ct)).Value;
        var owner = AppPasswordOwner.ServiceAccount(account.Id);
        var ofMachine = (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;
        var ofPerson = (await appPasswords.CreateAsync(account.Id.ToString(), "Phone", AppPasswordScope.Dav, Ct)).Value;

        ofMachine.Password.PrincipalKind.Should().Be(AppPasswordPrincipalKind.ServiceAccount);
        ofMachine.Password.UserId.Should().Be(account.Id.ToString());
        ofMachine.Password.GetOwner().Should().Be(owner);
        (await appPasswords.ListAsync(owner, Ct)).Should().ContainSingle().Which.Name.Should().Be("CI");
        (await appPasswords.ListAsync(account.Id.ToString(), Ct)).Should().ContainSingle().Which.Name.Should().Be("Phone");
        (await appPasswords.RevokeAsync(account.Id.ToString(), ofMachine.Password.Id, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.NotFound);

        var machine = await appPasswords.VerifyAsync(ofMachine.Secret, AppPasswordScope.Dav, Ct);
        machine!.PrincipalKind.Should().Be(AppPasswordPrincipalKind.ServiceAccount);
        machine.ServiceAccount!.Roles.Should().Equal("robot");
        var person = await appPasswords.VerifyAsync(ofPerson.Secret, AppPasswordScope.Dav, Ct);
        person!.PrincipalKind.Should().Be(AppPasswordPrincipalKind.User);
        person.ServiceAccount.Should().BeNull();
    }

    [Fact]
    public async Task Spec0094_FR004_AnUnknownServiceAccount_GetsNoAppPassword() {
        var (_, appPasswords, _) = Create();
        var owner = AppPasswordOwner.ServiceAccount(Guid.CreateVersion7());

        var issued = await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct);

        issued.Error.Code.Should().Be(ServiceAccountErrorCodes.NotFound);
        (await appPasswords.ListAllAsync(cancellationToken: Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0094_FR005_ADisabledServiceAccount_IsRefusedAtOnce_AndWorksAgainOnceEnabled() {
        var (accounts, appPasswords, time) = Create();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;
        var owner = AppPasswordOwner.ServiceAccount(account.Id);
        var issued = (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        await accounts.DisableAsync(account.Id, Ct);
        var disabledAt = time.GetUtcNow();
        time.Advance(TimeSpan.FromHours(1));
        (await accounts.DisableAsync(account.Id, Ct)).IsSuccess.Should().BeTrue();

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAsync(owner, Ct)).Should().ContainSingle()
            .Which.LastUsedAt.Should().BeNull("a refused credential was not used");
        (await accounts.FindAsync(account.Id, Ct))!.DisabledAt.Should().Be(disabledAt, "the first time counts");

        await accounts.EnableAsync(account.Id, Ct);
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0094_FR005_AStoreThatDoesNotReturnTheAccount_VerifiesNothingOfIt() {
        var inner = new InMemoryAppPasswordStore();
        await using var services = new ServiceCollection()
            .AddElarionAppPasswords()
            .AddSingleton<IServiceAccountStore>(inner)
            .AddSingleton<IAppPasswordStore>(new ForgetfulStore(inner))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var account = (await scope.ServiceProvider.GetRequiredService<IServiceAccounts>()
            .CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;
        var appPasswords = scope.ServiceProvider.GetRequiredService<IAppPasswords>();
        var issued = (await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI",
            AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0094_FR006_DeletingAServiceAccount_DeletesItsAppPasswords_AndNoOthers() {
        var (accounts, appPasswords, _) = Create();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;
        var issued = (await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI",
            AppPasswordScope.Dav, cancellationToken: Ct)).Value;
        await appPasswords.CreateAsync("user-1", "Phone", AppPasswordScope.Dav, Ct);

        (await accounts.DeleteAsync(account.Id, Ct)).IsSuccess.Should().BeTrue();

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAllAsync(cancellationToken: Ct)).Should().ContainSingle().Which.Name.Should().Be("Phone");
        (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).IsSuccess
            .Should().BeTrue("the name is free again");
    }

    [Fact]
    public async Task Spec0094_FR009_AnAdministratorListsEveryOnes_InPagesAndByKind_AndRevokesAny() {
        var (accounts, appPasswords, _) = Create();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;
        var phone = (await appPasswords.CreateAsync("user-1", "Phone", AppPasswordScope.Dav, Ct)).Value;
        await appPasswords.CreateAsync("user-2", "Tablet", AppPasswordScope.Dav, Ct);
        await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI", AppPasswordScope.Dav,
            cancellationToken: Ct);

        var first = await appPasswords.ListAllAsync(new AppPasswordQuery { Limit = 2 }, Ct);
        var second = await appPasswords.ListAllAsync(new AppPasswordQuery { Limit = 2, After = first[^1].Id }, Ct);
        first.Concat(second).Select(static password => password.Name).Should().BeEquivalentTo("Phone", "Tablet", "CI");
        first.Should().HaveCount(2);

        (await appPasswords.ListAllAsync(new AppPasswordQuery { PrincipalKind = AppPasswordPrincipalKind.ServiceAccount }, Ct))
            .Select(static password => password.Name).Should().Equal("CI");
        (await appPasswords.ListAllAsync(new AppPasswordQuery { PrincipalKind = AppPasswordPrincipalKind.User }, Ct))
            .Should().HaveCount(2);

        (await appPasswords.RevokeAnyAsync(phone.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(phone.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.RevokeAnyAsync(phone.Password.Id, Ct)).Error.Code.Should().Be(AppPasswordErrorCodes.NotFound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(AppPasswordQuery.MaxLimit + 1)]
    public async Task Spec0094_FR009_APageOfAnImpossibleSize_IsRefused(int limit) {
        var (_, appPasswords, _) = Create();

        var list = async () => await appPasswords.ListAllAsync(new AppPasswordQuery { Limit = limit }, Ct);

        await list.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ResolvingServiceAccounts_WithoutAStoreForThem_NamesTheRegistrations() {
        using var services = new ServiceCollection().AddElarionAppPasswords().BuildServiceProvider();
        using var scope = services.CreateScope();

        var resolve = () => scope.ServiceProvider.GetRequiredService<IServiceAccounts>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*IServiceAccountStore*AddElarionPostgreSqlAppPasswords*");
    }

    private static (IServiceAccounts Accounts, IAppPasswords AppPasswords, FakeTimeProvider Time) Create() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddElarionAppPasswords()
            .AddElarionInMemoryAppPasswordStore()
            .BuildServiceProvider()
            .CreateScope().ServiceProvider;
        return (services.GetRequiredService<IServiceAccounts>(), services.GetRequiredService<IAppPasswords>(), time);
    }

    /// <summary>A store of an application that knows nothing of service accounts when it looks a secret up.</summary>
    private sealed class ForgetfulStore(InMemoryAppPasswordStore inner) : IAppPasswordStore {
        public ValueTask<AppPasswordStoreOutcome> AddAsync(AppPasswordRecord record, int maxPerOwner,
            CancellationToken cancellationToken = default) {
            return inner.AddAsync(record, maxPerOwner, cancellationToken);
        }

        public ValueTask<AppPasswordStoreOutcome> ReplaceAsync(Guid id, AppPasswordRecord successor,
            DateTimeOffset? validUntil, int maxReplaced, CancellationToken cancellationToken = default) {
            return inner.ReplaceAsync(id, successor, validUntil, maxReplaced, cancellationToken);
        }

        public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner,
            CancellationToken cancellationToken = default) {
            return inner.ListAsync(owner, cancellationToken);
        }

        public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery query,
            CancellationToken cancellationToken = default) {
            return inner.ListAllAsync(query, cancellationToken);
        }

        public ValueTask<AppPasswordInfo?> FindAsync(AppPasswordOwner owner, Guid id,
            CancellationToken cancellationToken = default) {
            return inner.FindAsync(owner, id, cancellationToken);
        }

        public ValueTask<AppPasswordOwner?> RemoveAsync(AppPasswordOwner? owner, Guid id,
            CancellationToken cancellationToken = default) {
            return inner.RemoveAsync(owner, id, cancellationToken);
        }

        public ValueTask<IReadOnlyList<AppPasswordOwner>> RemoveHeldAsync(AppPasswordOwner? owner, AppPasswordHolder holder,
            CancellationToken cancellationToken = default) {
            return inner.RemoveHeldAsync(owner, holder, cancellationToken);
        }

        public async ValueTask<AppPasswordRecord?> FindByHashAsync(string hash,
            CancellationToken cancellationToken = default) {
            return await inner.FindByHashAsync(hash, cancellationToken) is { } record
                ? record with { ServiceAccount = null }
                : null;
        }

        public ValueTask<IReadOnlyList<AppPasswordRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids,
            CancellationToken cancellationToken = default) {
            return inner.FindManyAsync(ids, cancellationToken);
        }

        public ValueTask TouchAsync(Guid id, DateTimeOffset usedAt, DateTimeOffset staleBefore,
            CancellationToken cancellationToken = default) {
            return inner.TouchAsync(id, usedAt, staleBefore, cancellationToken);
        }
    }
}
