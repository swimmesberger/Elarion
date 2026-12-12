using System.Security.Claims;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The application under test (ADR-0154): the Billing host with every module it composes, the TimeTracking packaged
/// module included, started once per test class against a migrated PostgreSQL database of its own, leased from the test
/// run's container. A test that runs handlers opens a test scope, which is rolled back. The tests skip without a
/// container runtime.
/// </summary>
public sealed class BillingHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
    private WebApplicationFactory<Program>? _factory;

    /// <summary>The caller the host's development principal stands for: an administrator, who holds every permission.</summary>
    public static ClaimsPrincipal Admin { get; } =
        new(new ClaimsIdentity([new Claim("sub", "test-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

    /// <summary>Skips the test when no container runtime runs.</summary>
    public void SkipWhenUnavailable() {
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? "");
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:billing", database.ConnectionString));
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }

}
