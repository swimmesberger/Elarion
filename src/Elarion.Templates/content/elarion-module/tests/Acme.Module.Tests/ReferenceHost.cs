using System.Security.Claims;
using Elarion.Migrations;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Acme.Module.Contract;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The module's reference host: the module composed alone, with a stub of every required port, against a database of
/// its own on a PostgreSQL server in a container, migrated by the module's own stream and started. A test that runs
/// handlers opens a test scope, which is rolled back.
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
    /// The host's services: the module alone, the migrations, the database at <paramref name="connectionString"/>,
    /// and the stubs of the required ports unless <paramref name="withoutPorts"/> takes them away.
    /// </summary>
    public static HostApplicationBuilder Compose(string connectionString, bool withoutPorts = false) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Development
        });
        builder.Services.AddLogging();
        builder.Services.AddElarionMigrations();
        if (!withoutPorts)
            builder.Services.AddSingleton<IOwnerDirectory, StubOwners>();

        builder.AddElarion(elarion => elarion
            .UsePostgreSql(connectionString)
            // The module's schema is its own in the database too: its handlers run under its own role (ADR-0172).
            .EnforceModuleBoundaries()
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

    /// <summary>The stub of the required port: everybody but <c>nobody</c> may own an item.</summary>
    private sealed class StubOwners : IOwnerDirectory {
        public ValueTask<bool> ExistsAsync(string owner, CancellationToken cancellationToken) {
            return ValueTask.FromResult(owner != "nobody");
        }
    }
}
