extern alias lite;
using System.Security.Claims;
using Elarion.Sql.PostgreSql;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// An application under test (ADR-0154): a real host of the sample, started once per test class against a migrated
/// PostgreSQL database of its own, leased from the test run's container. A test that runs handlers opens a test scope,
/// which is rolled back; a test that sends HTTP requests resets the database first.
/// </summary>
/// <typeparam name="TEntryPoint">A type of the host's assembly, its <c>Program</c>.</typeparam>
public abstract class SampleHost<TEntryPoint>() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime
    where TEntryPoint : class {
    private WebApplicationFactory<TEntryPoint>? _factory;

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
        _factory = Factory(database.ConnectionString, static _ => { });
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }

    /// <summary>
    /// A host of its own over <paramref name="connectionString"/>, whose services <paramref name="configureServices"/>
    /// changes after the application registered them, with the module switches <paramref name="switches"/>.
    /// </summary>
    public static WebApplicationFactory<TEntryPoint> Factory(string connectionString,
        Action<IServiceCollection> configureServices, params (string Module, string Enabled)[] switches) {
        return new WebApplicationFactory<TEntryPoint>().WithWebHostBuilder(builder => {
            builder.UseSetting("ConnectionStrings:TimeTracking", connectionString);
            foreach (var (module, enabled) in switches)
                builder.UseSetting($"Modules:{module}:Enabled", enabled);
            builder.ConfigureTestServices(configureServices);
        });
    }
}

/// <summary>The sample's main host, <c>TimeTracking.Api</c>, which composes TimeTracking, Payroll and Statistics.</summary>
public sealed class TimeTrackingHost : SampleHost<Program> {
    /// <summary>The caller the sample's demo principal stands for: an administrator, who holds every permission.</summary>
    public static ClaimsPrincipal Admin { get; } = new(new ClaimsIdentity(
        [new Claim("sub", "test-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

    /// <summary>A host of its own, for a test that switches modules: over <paramref name="connectionString"/>.</summary>
    public static WebApplicationFactory<Program> Factory(string connectionString,
        params (string Module, string Enabled)[] switches) {
        return Factory(connectionString, static _ => { }, switches);
    }

    /// <summary>
    /// A host of its own over <paramref name="connectionString"/> that runs as <paramref name="module"/> (ADR-0248): every
    /// connection of its database starts with that module's role, so the database refuses whatever lies outside the
    /// module. The roles exist once the database is migrated, as the fixture's own host migrates it.
    /// </summary>
    public static WebApplicationFactory<Program> RunningAs(string module, string connectionString) {
        return Factory(connectionString,
            services => services.AddSingleton(new PostgreSqlModuleRoleOptions { RunAs = module }));
    }
}

/// <summary>The second host, <c>TimeTracking.Lite</c>, which composes TimeTracking and Statistics and not Payroll.</summary>
public sealed class TimeTrackingLiteHost : SampleHost<lite::Program>;
