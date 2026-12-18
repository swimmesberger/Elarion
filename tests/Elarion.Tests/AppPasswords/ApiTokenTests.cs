using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.AppPasswords;
using Elarion.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// API tokens without HTTP (spec 0081): the <c>api</c> scope (FR-001), the check of its names against the permission
/// catalog (FR-002), the expiry (FR-003, FR-004) and the expired passwords that make room under the cap (FR-005).
/// </summary>
public sealed class ApiTokenTests {
    private const string KeepTheBooks = "ledger:keep";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0081_FR001_AnApiScope_NamesPermissionsAndSets_InTheGivenOrder_WithoutDuplicates() {
        var scope = AppPasswordScope.Api("ledger.read", KeepTheBooks, "ledger.read");

        scope.Kind.Should().Be(AppPasswordScopeKind.Api);
        scope.Value.Should().Be("api:ledger.read,ledger:keep");
        scope.Permissions.Should().Equal("ledger.read", KeepTheBooks);
        AppPasswordScope.Dav.Permissions.Should().BeEmpty();
    }

    [Fact]
    public void Spec0081_FR001_AnApiScope_ReadsBackFromItsValue() {
        var scope = AppPasswordScope.Parse("api:ledger.read,ledger:keep");

        scope.Should().Be(AppPasswordScope.Api("ledger.read", KeepTheBooks));
        scope.Kind.Should().Be(AppPasswordScopeKind.Api);
        scope.Permissions.Should().Equal("ledger.read", KeepTheBooks);
    }

    [Theory]
    [InlineData("api:")]
    [InlineData("api:ledger.read,")]
    [InlineData("api:ledger.read,ledger.read")]
    [InlineData("api:a:b:c")]
    [InlineData("api:ledger read")]
    [InlineData("api::ledger")]
    public void Spec0081_FR001_AMalformedApiValue_DoesNotRead(string value) {
        AppPasswordScope.TryParse(value, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a,b")]
    [InlineData("ledger read")]
    [InlineData("a:b:c")]
    [InlineData(":ledger")]
    [InlineData("ledger:")]
    public void Spec0081_FR001_AnApiScope_RefusesANameOutsideTheGrammar(string name) {
        var create = () => AppPasswordScope.Api(name);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Spec0081_FR001_AnApiScope_NamesAtLeastOnePermission_AndFitsTheColumn() {
        ((Func<AppPasswordScope>)(() => AppPasswordScope.Api())).Should().Throw<ArgumentException>();

        var many = Enumerable.Range(0, 200).Select(static i => $"module{i}.read").ToArray();
        ((Func<AppPasswordScope>)(() => AppPasswordScope.Api(many))).Should().Throw<ArgumentException>()
            .WithMessage("*2000*");
    }

    [Fact]
    public async Task Spec0081_FR002_ATokenNamingKnownPermissionsAndSets_IsCreated() {
        var (appPasswords, _, _) = Create();

        var issued = await appPasswords.CreateAsync("user-1", "Export",
            AppPasswordScope.Api("ledger.read", KeepTheBooks), new AppPasswordCreateOptions(), Ct);

        issued.IsSuccess.Should().BeTrue();
        issued.Value.Password.Scope.Value.Should().Be("api:ledger.read,ledger:keep");
    }

    [Fact]
    public async Task Spec0081_FR002_ATokenNamingAnUnknownName_FailsAndStoresNothing() {
        var (appPasswords, _, _) = Create();

        var issued = await appPasswords.CreateAsync("user-1", "Export",
            AppPasswordScope.Api("ledger.reed", "ledger.read", "ledger:kept"), Ct);

        issued.IsSuccess.Should().BeFalse();
        issued.Error.Kind.Should().Be(ErrorKind.Validation);
        issued.Error.Code.Should().Be(AppPasswordErrorCodes.UnknownPermission);
        issued.Error.Data.Should().BeOfType<AppPasswordUnknownPermissionData>()
            .Which.Names.Should().Equal("ledger.reed", "ledger:kept");
        (await appPasswords.ListAsync("user-1", Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0081_FR002_AHostWithoutAPermissionCatalog_KnowsNoName() {
        var (appPasswords, _, _) = Create(catalog: false);

        var issued = await appPasswords.CreateAsync("user-1", "Export", AppPasswordScope.Api("ledger.read"), Ct);

        issued.Error.Code.Should().Be(AppPasswordErrorCodes.UnknownPermission);
    }

    [Fact]
    public async Task Spec0081_FR003_AnExpiryThatIsNotAfterNow_Fails() {
        var (appPasswords, time, _) = Create();

        var now = await appPasswords.CreateAsync("user-1", "Export", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow() }, Ct);
        var past = await appPasswords.CreateAsync("user-1", "Export", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddDays(-1) }, Ct);

        now.Error.Code.Should().Be(AppPasswordErrorCodes.InvalidExpiry);
        past.Error.Code.Should().Be(AppPasswordErrorCodes.InvalidExpiry);
        (await appPasswords.ListAsync("user-1", Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(AppPasswordScopeKind.Api)]
    [InlineData(AppPasswordScopeKind.Dav)]
    public async Task Spec0081_FR004_AnExpiredPassword_IsRefused_WhateverItsScope(AppPasswordScopeKind kind) {
        var (appPasswords, time, _) = Create();
        var scope = kind == AppPasswordScopeKind.Api ? AppPasswordScope.Api("ledger.read") : AppPasswordScope.Dav;
        var expiresAt = time.GetUtcNow().AddHours(1);
        var issued = (await appPasswords.CreateAsync("user-1", "Script", scope,
            new AppPasswordCreateOptions { ExpiresAt = expiresAt }, Ct)).Value;
        issued.Password.ExpiresAt.Should().Be(expiresAt);

        var before = await appPasswords.VerifyAsync(issued.Secret, kind, Ct);
        time.Advance(TimeSpan.FromHours(1));
        var after = await appPasswords.VerifyAsync(issued.Secret, kind, Ct);

        before.Should().NotBeNull();
        before.ExpiresAt.Should().Be(expiresAt);
        after.Should().BeNull("it expired at the hour");
        (await appPasswords.VerifyAsync(issued.Secret, scope, Ct)).Should().BeNull();
        (await appPasswords.ListAsync("user-1", Ct)).Should().ContainSingle("an expired password stays listed")
            .Which.ExpiresAt.Should().Be(expiresAt);
    }

    [Fact]
    public async Task Spec0081_FR005_ExpiredPasswordsMakeRoom_WhenTheUserCreatesTheNextOne() {
        var (appPasswords, time, _) = Create(maxPerUser: 2);
        await appPasswords.CreateAsync("user-1", "Lasting", AppPasswordScope.Dav, Ct);
        await appPasswords.CreateAsync("user-1", "Short", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddHours(1) }, Ct);
        await appPasswords.CreateAsync("user-2", "Short", AppPasswordScope.Dav,
            new AppPasswordCreateOptions { ExpiresAt = time.GetUtcNow().AddHours(1) }, Ct);
        (await appPasswords.CreateAsync("user-1", "Third", AppPasswordScope.Dav, Ct)).Error.Code
            .Should().Be(AppPasswordErrorCodes.LimitReached, "the short one has not expired yet");

        time.Advance(TimeSpan.FromHours(1));
        var third = await appPasswords.CreateAsync("user-1", "Third", AppPasswordScope.Dav, Ct);

        third.IsSuccess.Should().BeTrue();
        (await appPasswords.ListAsync("user-1", Ct)).Select(static password => password.Name)
            .Should().Equal("Lasting", "Third");
        (await appPasswords.ListAsync("user-2", Ct)).Should().ContainSingle("only the creating user's are removed");
    }

    private static (IAppPasswords AppPasswords, FakeTimeProvider Time, IServiceProvider Services) Create(
        bool catalog = true, int maxPerUser = 10) {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddElarionAppPasswords(configure: options => options.MaxPerUser = maxPerUser)
            .AddElarionInMemoryAppPasswordStore();
        if (catalog) services.AddSingleton<IPermissionCatalog>(Catalog());
        var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
        return (provider.GetRequiredService<IAppPasswords>(), time, provider);
    }

    internal static PermissionCatalog Catalog() {
        return new PermissionCatalog([
            new PermissionCatalogModule {
                Module = "Ledger",
                Permissions = [Entry("ledger.read"), Entry("ledger.book"), Entry("ledger.audit")],
                Roles = [],
                PermissionSets = [
                    new PermissionSetEntry {
                        Id = KeepTheBooks, Module = "Ledger", Name = "keep", Label = "Keep the books",
                        Permissions = ["ledger.read", "ledger.book"]
                    }
                ]
            }
        ]);
    }

    private static PermissionCatalogEntry Entry(string permission) {
        var dot = permission.LastIndexOf('.');
        return new PermissionCatalogEntry {
            Permission = permission, Resource = permission[..dot], Verb = permission[(dot + 1)..]
        };
    }
}
