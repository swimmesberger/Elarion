using System.Security.Claims;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The application under test (ADR-0154): the Billing host with every module it composes, the TimeTracking packaged
/// module included, started once per test class against a migrated PostgreSQL database of its own, leased from the test
/// run's container. A test that runs handlers opens a test scope, which is rolled back. The host runs no workers, so
/// a test runs the jobs it enqueued and the events it published itself (<c>Jobs.RunDueAsync</c>, <c>Events.DeliverAsync</c>). The tests skip without a container runtime.
/// </summary>
public class BillingHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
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
        _factory = CreateHost(database.ConnectionString, runWorker: false, ConfigureServices);
        return ValueTask.FromResult(_factory.Services);
    }

    /// <summary>
    /// Another Billing host on this fixture's database, as a second process would be: started on first use, stopped
    /// when disposed.
    /// </summary>
    /// <param name="runWorker">Whether the host runs the workers of jobs, queues and journals.</param>
    /// <param name="configureServices">Replaces services of the host, after the application registered its own.</param>
    /// <param name="settings">Configuration values of the host, over those of its appsettings.json.</param>
    public WebApplicationFactory<Program> CreateHost(bool runWorker, Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string>? settings = null) {
        return CreateHost(Database.ConnectionString, runWorker, configureServices, settings);
    }

    private static WebApplicationFactory<Program> CreateHost(string connectionString, bool runWorker,
        Action<IServiceCollection>? configureServices, IReadOnlyDictionary<string, string>? settings = null) {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            builder.UseSetting("ConnectionStrings:billing", connectionString);
            // A test may start a second host on the database, as a deployment of two nodes does, and each of them has to say so.
            builder.UseSetting("Elarion:SeveralNodes", "true");
            builder.UseSetting("Elarion:Queues:RunWorker", runWorker ? "true" : "false");
            builder.UseSetting("Elarion:Journals:RunWorker", runWorker ? "true" : "false");
            foreach (var (key, value) in settings ?? new Dictionary<string, string>()) builder.UseSetting(key, value);
            if (configureServices is not null) builder.ConfigureTestServices(configureServices);
        });
    }

    /// <summary>Replaces services of the host under test (not of the hosts <see cref="CreateHost(bool, Action{IServiceCollection}, IReadOnlyDictionary{string, string})"/> starts).</summary>
    protected virtual void ConfigureServices(IServiceCollection services) {
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }
}
