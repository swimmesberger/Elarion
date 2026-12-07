using System.Security.Claims;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// The application under test (ADR-0154): the real host, started once per test class against a migrated PostgreSQL
/// database of its own, leased from the test run's container. A test that runs handlers opens a test scope, which is
/// rolled back; a test that sends HTTP requests resets the database first.
/// </summary>
public sealed class TimeTrackingHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
    private WebApplicationFactory<Program>? _factory;

    /// <summary>The caller the sample's demo principal stands for: an administrator, who holds every permission.</summary>
    public static ClaimsPrincipal Admin { get; } = new(new ClaimsIdentity(
        [new Claim("sub", "test-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

    /// <summary>An HTTP client of the host.</summary>
    public HttpClient CreateClient() {
        return _factory?.CreateClient() ?? throw new InvalidOperationException("The host is not started.");
    }

    /// <summary>Skips the test when no container runtime runs.</summary>
    public void SkipWhenUnavailable() {
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? "");
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        _factory = Factory(database.ConnectionString);
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }

    /// <summary>A host of its own, for a test that switches modules: over <paramref name="connectionString"/>.</summary>
    public static WebApplicationFactory<Program> Factory(string connectionString,
        params (string Module, string Enabled)[] switches) {
        return Factory(connectionString, static _ => { }, switches);
    }

    /// <summary>
    /// A host of its own whose services <paramref name="configureServices"/> changes after the application registered
    /// them, for a test that takes something away.
    /// </summary>
    public static WebApplicationFactory<Program> Factory(string connectionString,
        Action<IServiceCollection> configureServices, params (string Module, string Enabled)[] switches) {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            builder.UseSetting("ConnectionStrings:TimeTracking", connectionString);
            foreach (var (module, enabled) in switches)
                builder.UseSetting($"Modules:{module}:Enabled", enabled);
            builder.ConfigureTestServices(configureServices);
        });
    }
}
