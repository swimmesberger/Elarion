using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The host's permission grants (ADR-0141): what each grant gives the default checker, and the start warning of a host
/// that grants nothing.
/// </summary>
public sealed class PermissionGrantTests {
    [Fact]
    public void GrantAllGivesTheRoleEveryPermission() {
        var options = new AuthorizationOptions().GrantAll("admin");

        Checker(options, roles: ["admin"]).Holds("invoices.create").Should().BeTrue();
        Checker(options, roles: ["admin"]).Holds("a.permission.no.catalog.lists").Should().BeTrue();
        Checker(options, roles: ["clerk"]).Holds("invoices.create").Should().BeFalse();
    }

    [Fact]
    public void GrantGivesTheRoleOnlyTheNamedPermissions() {
        var options = new AuthorizationOptions()
            .Grant("clerk", "invoices.list")
            .Grant("clerk", ["invoices.get"]);

        var clerk = Checker(options, roles: ["clerk"]);
        clerk.Holds("invoices.list").Should().BeTrue();
        clerk.Holds("invoices.get").Should().BeTrue();
        clerk.Holds("invoices.create").Should().BeFalse();
        Checker(options, roles: ["auditor"]).Holds("invoices.list").Should().BeFalse();
    }

    [Fact]
    public void GrantToAuthenticatedGivesEverySignedInCallerTheNamedPermissions() {
        var options = new AuthorizationOptions().GrantToAuthenticated("clients.list");

        Checker(options).Holds("clients.list").Should().BeTrue();
        Checker(options).Holds("clients.create").Should().BeFalse();
    }

    [Fact]
    public void GrantAllToAuthenticatedGivesEverySignedInCallerEveryPermission() {
        var options = new AuthorizationOptions().GrantAllToAuthenticated();

        Checker(options).Holds("clients.create").Should().BeTrue();
    }

    [Fact]
    public void AnAnonymousCallerHoldsNothingWhateverTheGrants() {
        var options = new AuthorizationOptions()
            .GrantAllToAuthenticated()
            .GrantToAuthenticated("clients.list")
            .GrantAll("admin");

        Checker(options, roles: ["admin"], authenticated: false).Holds("clients.list").Should().BeFalse();
    }

    [Fact]
    public void GrantFromClaimsSetsTheClaimTypeAndCountsAsAGrant() {
        var options = new AuthorizationOptions().GrantFromClaims("perm");

        options.PermissionClaimType.Should().Be("perm");
        options.HasGrants.Should().BeTrue();
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("perm", "clients.list")] };
        var checker = new ClaimsPermissionChecker(user, options);
        checker.Holds("clients.list").Should().BeTrue();
        checker.Holds("clients.create").Should().BeFalse();
    }

    [Fact]
    public void ClaimsAreHonouredBesideTheGrants() {
        var options = new AuthorizationOptions().Grant("clerk", "invoices.list");
        var user = new FakeCurrentUser {
            IsAuthenticated = true, Roles = ["clerk"], Claims = [("permission", "invoices.create")]
        };
        var checker = new ClaimsPermissionChecker(user, options);

        checker.Holds("invoices.list").Should().BeTrue();
        checker.Holds("invoices.create").Should().BeTrue();
        checker.Holds("invoices.delete").Should().BeFalse();
    }

    [Fact]
    public void FreshOptionsHaveNoGrant() {
        new AuthorizationOptions().HasGrants.Should().BeFalse();
        new AuthorizationOptions().Grant("clerk", "invoices.list").HasGrants.Should().BeTrue();
        new AuthorizationOptions().GrantToAuthenticated("invoices.list").HasGrants.Should().BeTrue();
        new AuthorizationOptions().GrantAllToAuthenticated().HasGrants.Should().BeTrue();
        new AuthorizationOptions().GrantAll("admin").HasGrants.Should().BeTrue();
    }

    [Fact]
    public async Task AHostWithoutAGrantWarnsAtStart() {
        var entries = await StartAsync(services => {
            AddCatalog(services, permissions: ["invoices.create"]);
            services.AddElarionAuthorization();
        });

        entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("No permission is granted").And.Contain("GrantAll");
    }

    // Regression: an application whose operations are all [AllowAnonymous] has no permission to grant, so a host that
    // grants nothing is not misconfigured and gets no warning.
    [Fact]
    public async Task AHostWithoutAPermissionToGrantDoesNotWarn() {
        var entries = await StartAsync(services => services.AddElarionAuthorization());

        entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    // A role requirement is decided by the caller's roles, not by a grant.
    [Fact]
    public async Task AHostWhoseOperationsRequireOnlyRolesDoesNotWarn() {
        var entries = await StartAsync(services => {
            AddCatalog(services, roles: ["admin"]);
            services.AddElarionAuthorization();
        });

        entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task AHostWithAGrantDoesNotWarn() {
        var entries = await StartAsync(services => {
            AddCatalog(services, permissions: ["invoices.create"]);
            services.AddElarionAuthorization(grants => grants.GrantAll("admin"));
        });

        entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task AHostWithItsOwnPermissionCheckerDoesNotWarn() {
        var entries = await StartAsync(services => {
            AddCatalog(services, permissions: ["invoices.create"]);
            services.AddScoped<IPermissionChecker, DenyAllChecker>();
            services.AddElarionAuthorization();
        });

        entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    // What a module's generated catalog registration contributes.
    private static void AddCatalog(
        IServiceCollection services,
        IReadOnlyList<string>? permissions = null,
        IReadOnlyList<string>? roles = null) {
        services.AddSingleton(new PermissionCatalogModule {
            Module = "Invoicing",
            Permissions = [
                ..(permissions ?? []).Select(static permission => new PermissionCatalogEntry {
                    Permission = permission,
                    Resource = permission[..permission.LastIndexOf('.')],
                    Verb = permission[(permission.LastIndexOf('.') + 1)..]
                })
            ],
            Roles = roles ?? []
        });
    }

    private static ClaimsPermissionChecker Checker(
        AuthorizationOptions options,
        IReadOnlyList<string>? roles = null,
        bool authenticated = true) {
        return new ClaimsPermissionChecker(
            new FakeCurrentUser { IsAuthenticated = authenticated, Roles = roles ?? [] }, options);
    }

    private static async Task<IReadOnlyCollection<(LogLevel Level, string Message)>> StartAsync(
        Action<IServiceCollection> configure) {
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(provider));
        configure(services);
        await using var serviceProvider = services.BuildServiceProvider();

        foreach (var hosted in serviceProvider.GetServices<IHostedService>())
            await hosted.StartAsync(TestContext.Current.CancellationToken);

        return provider.Entries;
    }

    private sealed class DenyAllChecker : IPermissionChecker {
        public bool Holds(string permission) {
            return false;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) {
            return new Logger(Entries);
        }

        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return true;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) {
                entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }
}
