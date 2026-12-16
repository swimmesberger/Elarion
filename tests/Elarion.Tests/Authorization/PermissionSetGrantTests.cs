using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Authorization;
using Elarion.Session;
using Elarion.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Granting permission sets (spec 0064, FR-009 to FR-012 and FR-016): a set id in a grant gives a role every permission
/// of the set as the running module declares it, a set id in a claim gives nothing, an unknown set refuses the start
/// unless its module is switched off, the session lists permissions and never sets, and the grant snapshot names what
/// each role gained and lost.
/// </summary>
public sealed class PermissionSetGrantTests {
    private const string BookTime = "timeTracking:bookTime";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ARoleGrantedASet_HoldsEveryPermissionOfTheSet_AndNoOther() {
        using var services = Services(grants => grants.Grant("employee", BookTime, "invoices.list"));

        var employee = Checker(services, roles: ["employee"]);
        employee.Holds("timeTracking.book").Should().BeTrue();
        employee.Holds("timeTracking.listEntries").Should().BeTrue();
        employee.Holds("invoices.list").Should().BeTrue("a set and a permission mix in one grant");
        employee.Holds("timeTracking.addTask").Should().BeFalse("the set does not hold it");
        Checker(services, roles: ["clerk"]).Holds("timeTracking.book").Should().BeFalse();
    }

    [Fact]
    public void ASetGrantedToEveryAuthenticatedCaller_IsHeldByEverySignedInCaller() {
        using var services = Services(grants => grants.GrantToAuthenticated(BookTime));

        Checker(services).Holds("timeTracking.book").Should().BeTrue();
        Checker(services, authenticated: false).Holds("timeTracking.book").Should().BeFalse();
    }

    [Fact]
    public void ASetIdInAPermissionClaim_GrantsNothing() {
        using var services = Services(grants => grants.GrantFromClaims());
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("permission", BookTime)] };

        new ClaimsPermissionChecker(user, services.GetRequiredService<IPermissionGrants>())
            .Holds("timeTracking.book").Should().BeFalse("sets are what a host grants, never what a token carries");
    }

    [Fact]
    public void TheSet_IsExpandedAsTheRunningModuleDeclaresIt() {
        using var services = Services(
            grants => grants.Grant("employee", BookTime),
            bookTime: ["timeTracking.book", "timeTracking.listEntries", "timeTracking.exportEntries"]);

        Checker(services, roles: ["employee"]).Holds("timeTracking.exportEntries")
            .Should().BeTrue("a module version that widens the set widens the grant");
    }

    [Fact]
    public async Task AGrantOfASetNoModuleDeclares_RefusesTheStart_NamingTheDeclaredSets() {
        using var services = Services(grants => grants.Grant("employee", "timeTracking:bookTyme"));

        var start = () => StartAsync(services);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("\"timeTracking:bookTyme\"").And.Contain("\"timeTracking:bookTime\"");
    }

    [Fact]
    public async Task AGrantOfASetOfASwitchedOffModule_DoesNotRefuseTheStart() {
        using var services = Services(
            grants => grants.Grant("employee", BookTime, "reporting:readReports"),
            configuration: new Dictionary<string, string?> { ["Modules:Reporting:Enabled"] = "false" });

        await StartAsync(services);
    }

    [Fact]
    public async Task TheSession_ListsTheSetsPermissions_AndNoSetId() {
        using var services = Services(grants => grants.Grant("employee", BookTime));
        var user = new FakeCurrentUser { IsAuthenticated = true, UserId = "u-1", Roles = ["employee"] };
        var grants = services.GetRequiredService<IPermissionGrants>();
        var handler = new SessionHandler(
            user, new ClientCapabilityManifest { Modules = [] }, services.GetRequiredService<AuthorizationOptions>(),
            permissionChecker: new ClaimsPermissionChecker(user, grants),
            permissionCatalog: services.GetRequiredService<IPermissionCatalog>());

        var session = (await handler.HandleAsync(new SessionRequest(), Ct)).Value!;

        session.User.Permissions.Should().BeEquivalentTo(["timeTracking.book", "timeTracking.listEntries"]);
    }

    [Fact]
    public async Task TheGrantSnapshot_IsWritten_AndFails_WhenNoFileIsCommitted() {
        using var services = Services(grants => grants.GrantAll("admin").Grant("employee", BookTime));
        var path = TempFile();

        var verify = () => ElarionGrantSnapshot.VerifyAsync(services, path, Ct);

        (await verify.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("commit it");
        var written = await File.ReadAllTextAsync(path, Ct);
        written.Should().Be(ElarionGrantSnapshot.Of(services));
        written.Should().Contain("\"employee\": [\n      \"timeTracking.book\",\n      \"timeTracking.listEntries\"\n    ]");
        written.Should().NotContain(BookTime, "a snapshot lists what a caller holds, never a set id");
        await ElarionGrantSnapshot.VerifyAsync(services, path, Ct);
    }

    [Fact]
    public async Task TheGrantSnapshot_NamesWhatEachRoleGainedAndLost_AndIsRewritten() {
        var path = TempFile();
        using (var before = Services(grants => grants.Grant("employee", BookTime).Grant("clerk", "invoices.list")))
            await File.WriteAllTextAsync(path, ElarionGrantSnapshot.Of(before), Ct);
        using var after = Services(
            grants => grants.Grant("employee", BookTime).Grant("clerk", "timeTracking.addTask"),
            bookTime: ["timeTracking.book", "timeTracking.exportEntries"]);

        var verify = () => ElarionGrantSnapshot.VerifyAsync(after, path, Ct);

        (await verify.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("Role 'employee' gained timeTracking.exportEntries.")
            .And.Contain("Role 'employee' lost timeTracking.listEntries.")
            .And.Contain("Role 'clerk' gained timeTracking.addTask.")
            .And.Contain("Role 'clerk' lost invoices.list.");
        (await File.ReadAllTextAsync(path, Ct)).Should().Be(ElarionGrantSnapshot.Of(after));
    }

    // A host with TimeTracking's catalog entry, its "bookTime" set listing bookTime, and an invoicing permission.
    private static ServiceProvider Services(
        Action<AuthorizationOptions> configure,
        IReadOnlyList<string>? bookTime = null,
        IReadOnlyDictionary<string, string?>? configuration = null) {
        string[] permissions = [
            "timeTracking.book", "timeTracking.listEntries", "timeTracking.addTask", "timeTracking.exportEntries"
        ];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()).Build());
        services.AddSingleton(new PermissionCatalogModule {
            Module = "TimeTracking",
            Permissions = [.. permissions.Select(Entry)],
            Roles = [],
            PermissionSets = [
                new PermissionSetEntry {
                    Id = BookTime, Module = "TimeTracking", Name = "bookTime", Label = "Book time",
                    Permissions = bookTime ?? ["timeTracking.book", "timeTracking.listEntries"]
                }
            ]
        });
        services.AddSingleton(new PermissionCatalogModule {
            Module = "Invoicing", Permissions = [Entry("invoices.list")], Roles = []
        });
        services.AddElarionAuthorization(configure);
        return services.BuildServiceProvider();
    }

    private static PermissionCatalogEntry Entry(string permission) {
        var dot = permission.LastIndexOf('.');
        return new PermissionCatalogEntry {
            Permission = permission, Resource = permission[..dot], Verb = permission[(dot + 1)..]
        };
    }

    private static ClaimsPermissionChecker Checker(
        IServiceProvider services, IReadOnlyList<string>? roles = null, bool authenticated = true) {
        return new ClaimsPermissionChecker(
            new FakeCurrentUser { IsAuthenticated = authenticated, Roles = roles ?? [] },
            services.GetRequiredService<IPermissionGrants>());
    }

    private static async Task StartAsync(IServiceProvider services) {
        foreach (var hosted in services.GetServices<IHostedService>())
            await hosted.StartAsync(Ct);
    }

    private static string TempFile() {
        var folder = Directory.CreateTempSubdirectory("elarion-grants-");
        return Path.Combine(folder.FullName, ElarionGrantSnapshot.FileName);
    }
}
