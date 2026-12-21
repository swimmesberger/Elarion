using System.Security.Claims;
using Elarion.Migrations;
using Elarion.Testing.AspNetCore;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Acme.Module.Contract;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The module's reference host: the module composed alone, with a stub of every required port, against a database of
/// its own on a PostgreSQL server in a container, migrated by the module's own stream and started as a web host served
/// in memory, with every route of the module mapped. A test that runs handlers opens a test scope, which is rolled
/// back; a test that calls the module over HTTP (<see cref="ElarionWebTestFixture.CreateClient"/>) resets first.
/// </summary>
public sealed class ReferenceHost() : ElarionWebTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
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
    /// <remarks>
    /// An empty builder: it reads no <c>appsettings.json</c> and no environment variable of the machine the tests run on.
    /// </remarks>
    public static WebApplicationBuilder Compose(string connectionString, bool withoutPorts = false) {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions {
            EnvironmentName = Environments.Development
        });
        // Served in memory, never on a port; the schema and missing-port tests build it without the fixture.
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddLogging();
        builder.Services.AddElarionMigrations();
        if (!withoutPorts)
            builder.Services.AddSingleton<IOwnerDirectory, StubOwners>();

        builder.AddElarion(elarion => elarion
            .UsePostgreSql(connectionString)
            // The host runs as the module (ADR-0248): every connection starts with the module's role, so a statement
            // on a relation outside the module's schema and the surfaces it may read fails in these tests (SQLSTATE
            // 42501), whatever SQL text the build saw. Migrations connect as the login and create the role.
            .UseModuleRoles(roles => roles.RunAs = "TemplateModule")
            .UseCurrentUser(user => user.UserIdClaimType = "sub")
            .UseAuthorization(grants => grants.GrantAll("admin")));
        return builder;
    }

    protected override WebApplicationBuilder CreateBuilder(ElarionTestDatabase database) {
        return Compose(database.ConnectionString);
    }

    /// <summary>The stub of the required port: everybody but <c>nobody</c> may own an item.</summary>
    private sealed class StubOwners : IOwnerDirectory {
        public ValueTask<bool> ExistsAsync(string owner, CancellationToken cancellationToken) {
            return ValueTask.FromResult(owner != "nobody");
        }
    }
}
