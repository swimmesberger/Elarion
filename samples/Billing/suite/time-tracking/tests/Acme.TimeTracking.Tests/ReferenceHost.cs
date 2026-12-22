using System.Security.Claims;
using Acme.TimeTracking.Contract;
using Elarion.Migrations;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Acme.TimeTracking.Tests;

/// <summary>
/// The module's reference host: the module composed alone, with a stub of its required port, against a database of its
/// own on a PostgreSQL server in a container, migrated by the module's own stream and started. A test that runs handlers
/// opens a test scope, which is rolled back.
/// </summary>
public sealed class ReferenceHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
    private IHost? _host;

    /// <summary>An administrator, who holds every permission of the module.</summary>
    public static ClaimsPrincipal Admin { get; } = new(new ClaimsIdentity(
        [new Claim("sub", "test-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

    /// <summary>Skips the test when no container runtime runs.</summary>
    public void SkipWhenUnavailable() {
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? "");
    }

    /// <summary>
    /// The host's services: the module alone, the migrations, the database at <paramref name="connectionString"/>, and
    /// the stub of the required port unless <paramref name="withoutPorts"/> takes it away.
    /// </summary>
    public static HostApplicationBuilder Compose(string connectionString, bool withoutPorts = false) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Development
        });
        builder.Services.AddLogging();
        builder.Services.AddElarionMigrations();
        if (!withoutPorts)
            builder.Services.AddSingleton<IBookingTargets, StubTargets>();

        builder.AddElarion(elarion => elarion
            .UsePostgreSql(connectionString)
            // The host runs as the module (ADR-0248): every connection starts with the module's role, so a statement
            // on a relation outside the module's schema and the surfaces it may read fails in these tests (SQLSTATE
            // 42501), whatever SQL text the build saw. Migrations connect as the login and create the role.
            .UseModuleRoles(roles => roles.RunAs = "TimeTracking")
            .UseCurrentUser(user => user.UserIdClaimType = "sub")
            .UseAuthorization(grants => grants.GrantAll("admin")));
        return builder;
    }

    protected override async ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        _host = Compose(database.ConnectionString).Build();
        await _host.StartAsync(cancellationToken);
        return _host.Services;
    }

    protected override async ValueTask StopHostAsync() {
        if (_host is null) return;

        await _host.StopAsync();
        _host.Dispose();
    }

    /// <summary>The stub of the required port: two targets, <c>t-1</c> and <c>t-2</c>; any other id is unknown.</summary>
    private sealed class StubTargets : IBookingTargets {
        private static readonly BookingTarget[] Targets = [new("t-1", "First target"), new("t-2", "Second target")];

        public ValueTask<IReadOnlyList<BookingTarget>> SearchAsync(string? text, int limit,
            CancellationToken cancellationToken) {
            IReadOnlyList<BookingTarget> found = [
                .. Targets.Where(target => text is null || target.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                    .Take(limit)
            ];
            return ValueTask.FromResult(found);
        }

        public ValueTask<BookingTarget?> FindAsync(string id, CancellationToken cancellationToken) {
            return ValueTask.FromResult(Targets.FirstOrDefault(target => target.Id == id));
        }
    }
}
