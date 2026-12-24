using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.AppPasswords.PostgreSql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The app-password store, written once against the SQL session (ADR-0145), on real PostgreSQL in both hosts it must
/// work in unchanged, and the adoption path's data contract. The table comes from the store's migration stream.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAppPasswordIntegrationTests(PostgreSqlAppPasswordFixture fixture)
    : IClassFixture<PostgreSqlAppPasswordFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CreateListVerifyRevoke_RoundTrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var userId = NewUserId();
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();

        var dav = (await appPasswords.CreateAsync(userId, "iPhone", AppPasswordScope.Dav, Ct)).Value;
        var feed = (await appPasswords.CreateAsync(userId, "Outlook", AppPasswordScope.CalendarFeed("shifts", "u-1"), Ct)).Value;

        var list = await appPasswords.ListAsync(userId, Ct);
        list.Select(password => password.Name).Should().Equal("iPhone", "Outlook");
        list[1].Scope.Should().Be(AppPasswordScope.CalendarFeed("shifts", "u-1"));
        list[0].LastUsedAt.Should().BeNull();

        var match = await appPasswords.VerifyAsync(dav.Secret, AppPasswordScope.Dav, Ct);
        match.Should().NotBeNull();
        match!.UserId.Should().Be(userId);
        (await appPasswords.VerifyAsync(feed.Secret, AppPasswordScopeKind.CalendarFeed, Ct))!.Scope.CalendarKey
            .Should().Be("u-1");
        (await appPasswords.ListAsync(userId, Ct))[0].LastUsedAt.Should().NotBeNull();

        (await appPasswords.RevokeAsync(NewUserId(), dav.Password.Id, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.NotFound);
        (await appPasswords.RevokeAsync(userId, dav.Password.Id, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(dav.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.ListAsync(userId, Ct)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ACreationInARolledBackUnitOfWork_IsKept(StoreHost kind) {
        // The store works on a session of its own: issuing a credential is not part of the request's business
        // transaction, as it was not with the EF Core store's scope of its own.
        var host = await fixture.GetHostAsync(kind);
        var userId = NewUserId();
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IAppPasswords>().CreateAsync(userId, "iPhone", AppPasswordScope.Dav, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await using var verify = host.CreateScope();
        (await verify.Get<IAppPasswords>().ListAsync(userId, Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task TheTable_HasThePublishedNamesAUniqueHashIndexAndIdentitySizedUserIds() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        var columns = await host.ScalarAsync<string>(
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns "
            + "WHERE table_name = 'elarion_app_passwords'");
        var uniqueIndexes = await host.ScalarAsync<string>(
            "SELECT string_agg(indexdef, ';') FROM pg_indexes "
            + "WHERE tablename = 'elarion_app_passwords' AND indexdef LIKE 'CREATE UNIQUE INDEX%'");
        var userIdLength = await host.ScalarAsync<int>(
            "SELECT character_maximum_length FROM information_schema.columns "
            + "WHERE table_name = 'elarion_app_passwords' AND column_name = 'user_id'");

        columns.Should().Be("created_at,expires_at,hash,holder_id,holder_kind,id,last_used_at,name,"
                            + "replaced_at,replaced_by_id,scope,service_account_id,user_id");
        uniqueIndexes.Should().Contain("(hash)");
        // Bounded like ASP.NET Core Identity's keys, so an Identity user id always fits.
        userIdLength.Should().Be(AppPasswordOptions.MaxUserIdLength).And.Be(256);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentCreations_NeverPassTheCap(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var nodeA = fixture.CreatePeer(host, CapAt(3));
        await using var nodeB = fixture.CreatePeer(host, CapAt(3));
        var userId = NewUserId();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index => {
            var node = index % 2 == 0 ? nodeA : nodeB;
            await using var scope = node.CreateScope();
            return await scope.Get<IAppPasswords>().CreateAsync(userId, $"device {index}", AppPasswordScope.Dav, Ct);
        }));

        results.Count(result => result.IsSuccess).Should().Be(3);
        results.Where(result => !result.IsSuccess).Should()
            .OnlyContain(result => result.Error.Code == AppPasswordErrorCodes.LimitReached);
        await using var verify = nodeA.CreateScope();
        (await verify.Get<IAppPasswords>().ListAsync(userId, Ct)).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TheLastUse_IsWrittenAtMostOncePerInterval(StoreHost kind) {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));
        var shared = await fixture.GetHostAsync(kind);
        await using var host = fixture.CreatePeer(shared, services => services.AddSingleton<TimeProvider>(time));
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var userId = NewUserId();
        var issued = (await appPasswords.CreateAsync(userId, "iPhone", AppPasswordScope.Dav, Ct)).Value;

        await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        var first = time.GetUtcNow();
        time.Advance(TimeSpan.FromMinutes(14));
        await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        (await appPasswords.ListAsync(userId, Ct))[0].LastUsedAt.Should().Be(first);

        time.Advance(TimeSpan.FromMinutes(2));
        await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct);
        (await appPasswords.ListAsync(userId, Ct))[0].LastUsedAt.Should().Be(time.GetUtcNow());

        // The store's own condition holds when a node with a stale read writes anyway.
        var store = host.Services.GetRequiredService<IAppPasswordStore>();
        await store.TouchAsync(issued.Password.Id, time.GetUtcNow().AddMinutes(1), time.GetUtcNow().AddMinutes(-15), Ct);
        (await appPasswords.ListAsync(userId, Ct))[0].LastUsedAt.Should().Be(time.GetUtcNow());
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0081_FR005_ExpiredPasswordsMakeRoom_AndAnApiTokenExpires(StoreHost kind) {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var shared = await fixture.GetHostAsync(kind);
        await using var host = fixture.CreatePeer(shared, services => {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<Elarion.Abstractions.Authorization.IPermissionCatalog>(ApiTokenTests.Catalog());
            CapAt(2)(services);
        });
        await using var scope = host.CreateScope();
        var appPasswords = scope.Get<IAppPasswords>();
        var userId = NewUserId();
        var expiresAt = time.GetUtcNow().AddHours(1);
        await appPasswords.CreateAsync(userId, "Lasting", AppPasswordScope.Dav, Ct);
        var token = (await appPasswords.CreateAsync(userId, "Script", AppPasswordScope.Api("ledger.read", "ledger:keep"),
            new AppPasswordCreateOptions { ExpiresAt = expiresAt }, Ct)).Value;

        var match = await appPasswords.VerifyAsync(token.Secret, AppPasswordScopeKind.Api, Ct);
        match!.Scope.Permissions.Should().Equal("ledger.read", "ledger:keep");
        match.ExpiresAt.Should().Be(expiresAt);
        (await appPasswords.ListAsync(userId, Ct))[1].ExpiresAt.Should().Be(expiresAt);
        (await appPasswords.CreateAsync(userId, "Third", AppPasswordScope.Dav, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached);

        time.Advance(TimeSpan.FromHours(1));
        (await appPasswords.VerifyAsync(token.Secret, AppPasswordScopeKind.Api, Ct)).Should().BeNull();
        (await appPasswords.CreateAsync(userId, "Third", AppPasswordScope.Dav, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.ListAsync(userId, Ct)).Select(static password => password.Name)
            .Should().Equal("Lasting", "Third");
    }

    [Fact]
    public async Task Spec0081_FR001_TheTable_HoldsAnApiScopeOfTheFullLength() {
        var shared = await fixture.GetHostAsync(StoreHost.Sql);
        await using var scope = shared.CreateScope();
        var store = scope.Get<IAppPasswordStore>();
        var names = Enumerable.Range(0, 280).Select(static i => $"m{i:000}.r").ToArray();
        var apiScope = AppPasswordScope.Api(names);
        apiScope.Value.Length.Should().BeGreaterThan(1900);
        var record = new AppPasswordRecord {
            Id = Guid.CreateVersion7(), UserId = NewUserId(), Name = "Wide", Scope = apiScope,
            Hash = Guid.CreateVersion7().ToString("N"), CreatedAt = DateTimeOffset.UtcNow
        };

        (await store.AddAsync(record, 10, Ct)).Should().Be(AppPasswordStoreOutcome.Stored);

        (await store.FindByHashAsync(record.Hash, Ct))!.Scope.Should().Be(apiScope);
    }

    [Theory]
    [InlineData("elap_")]
    [InlineData("legacy_")]
    public async Task Adoption_ARowCopiedWithItsHash_VerifiesThroughTheDefaultCredentialCheck(string secretPrefix) {
        var shared = await fixture.GetHostAsync(StoreHost.Sql);
        var userId = NewUserId();
        var secret = secretPrefix + "Zm9vYmFyYmF6cXV4cXV1eGNvcmdlZ3JhdWx0Z2FycGx5";
        var id = Guid.CreateVersion7();
        // The migration step of an adopting application: plain SQL, the old row's hash unchanged.
        await shared.ScalarAsync<object>(
            "INSERT INTO elarion_app_passwords (id, user_id, name, scope, hash, created_at, last_used_at) "
            + "VALUES ($1, $2, 'Thunderbird', 'dav', $3, now() - interval '400 days', NULL) RETURNING 1",
            id, userId, AppPasswordsTests.IndependentHash(secret));

        await using var host = await AppPasswordTestHost.StartAsync(services => {
            services.AddElarionPostgreSql(shared.ConnectionString);
            services.AddElarionPostgreSqlAppPasswords(configure: options => options.SecretPrefix = "new_");
        });

        var response = await host.GetAsync("/dav/whoami", "someone@example.com", secret);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AppPasswordTestHost.BodyAsync(response)).Should().Be($"{userId}|{id}|dav|Test");
        var issued = await host.CreateAsync(userId, AppPasswordScope.Dav, "New phone");
        issued.Secret.Should().StartWith("new_");
    }

    private static Action<IServiceCollection> CapAt(int maxPerUser) {
        return services => services.Configure<AppPasswordOptions>(options => options.MaxPerUser = maxPerUser);
    }

    private static string NewUserId() {
        return Guid.CreateVersion7().ToString();
    }
}

/// <summary>The app-password store on the shared store fixture: its table created by the store's migration stream.</summary>
public sealed class PostgreSqlAppPasswordFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlAppPasswords();
    }
}
