using System.Security.Claims;
using Elarion.Abstractions.Webhooks;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;

namespace Elarion.Testing.AspNetCore;

/// <summary>
/// The test fixture of a web host a test composes (spec 0055): an <see cref="ElarionTestFixture"/> whose host is built
/// on a <see cref="WebApplicationBuilder"/> and served in memory through ASP.NET's test server, with every Elarion route
/// mapped, so a test calls the composed modules' <c>[HttpEndpoint]</c> routes, the routes their <c>MapEndpoints</c>
/// hooks map and the operation wire over HTTP, as a caller it chooses. A packaged module's reference host is one; an
/// application with an entry point keeps using <c>WebApplicationFactory</c> with <see cref="ElarionTestFixture"/>.
/// </summary>
/// <remarks>
/// <para>
/// The fixture adds the test server to the builder <see cref="CreateBuilder"/> returns, builds the application, sets up
/// its request pipeline with <see cref="ConfigurePipeline"/> and starts it; no network port is opened. Everything
/// <see cref="ElarionTestFixture"/> offers works alongside: a test scope that is rolled back, a reset, the statement log.
/// </para>
/// <para>
/// A request over HTTP runs in a scope of its own and commits. A test that calls the host over HTTP resets first
/// (<see cref="ElarionTestFixture.ResetAsync"/>); <see cref="CreateClient"/> records that the test commits, so the next
/// test scope of the fixture starts from a reset.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class ReferenceHost() : ElarionWebTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
///     public static WebApplicationBuilder Compose(string connectionString) {
///         var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
///         builder.Services.AddRouting();
///         builder.AddElarion(elarion =&gt; elarion.UsePostgreSql(connectionString));
///         return builder;
///     }
///
///     protected override WebApplicationBuilder CreateBuilder(ElarionTestDatabase database) =&gt; Compose(database.ConnectionString);
/// }
///
/// public sealed class ItemTests(ReferenceHost host) : IClassFixture&lt;ReferenceHost&gt; {
///     [Fact]
///     public async Task AnItem_IsAdded() {
///         await host.ResetAsync();
///         using var client = host.CreateClient(Users.Admin);
///         var response = await client.PostAsJsonAsync("/items", new AddItemCommand("lamp"));
///         response.EnsureSuccessStatusCode();
///     }
/// }
/// </code>
/// </example>
public abstract class ElarionWebTestFixture : ElarionTestFixture {
    private WebApplication? _app;

    /// <summary>Creates the fixture over the server its databases come from.</summary>
    /// <param name="server">The server: <c>PostgreSqlTestServer.Default</c>, <see cref="SqliteTestServer.Default"/>, or one of the run's own.</param>
    protected ElarionWebTestFixture(TestDatabaseServer server) : base(server) {
    }

    /// <summary>
    /// Composes the host under test against <paramref name="database"/>: a <see cref="WebApplicationBuilder"/> on which
    /// <c>AddElarion</c> was called with <see cref="ElarionTestDatabase.ConnectionString"/> as the connection string, or
    /// whose services <see cref="ElarionTestDatabase.Redirect"/> redirects. The fixture adds the test server unless the
    /// builder has it (<c>builder.WebHost.UseTestServer()</c>, for a builder a test also builds without the fixture);
    /// the builder is not built.
    /// </summary>
    /// <param name="database">The fixture's database.</param>
    protected abstract WebApplicationBuilder CreateBuilder(ElarionTestDatabase database);

    /// <summary>
    /// Sets up the request pipeline of the built application before it starts. The default adds Elarion's middleware
    /// and maps every Elarion route (<c>app.UseElarion(); app.MapElarion();</c>); the application adds authentication
    /// and authorization itself when the host registered them. Override it to add middleware or to map routes another
    /// way.
    /// </summary>
    /// <param name="app">The built application, not started.</param>
    protected virtual void ConfigurePipeline(WebApplication app) {
        ArgumentNullException.ThrowIfNull(app);
        app.UseElarion();
        app.MapElarion();
    }

    /// <summary>
    /// An HTTP client of the in-memory host whose requests reach the pipeline with <paramref name="user"/> as their
    /// caller, anonymous without one. The caller is set on the request inside the test server, not sent as a credential,
    /// so it holds whatever authentication the host registers: the host's scheme replaces it only when a request
    /// carries that scheme's own credentials. Dispose the client after the test.
    /// </summary>
    /// <param name="user">The caller, with the claims and roles the handlers' permissions ask for.</param>
    /// <returns>A client whose base address is the in-memory host.</returns>
    /// <exception cref="InvalidOperationException">The fixture is not initialized, or its server is unavailable.</exception>
    public HttpClient CreateClient(ClaimsPrincipal? user = null) {
        _ = Services; // the fixture is ready, or this says why not
        var server = _app!.GetTestServer();
        var caller = user ?? new ClaimsPrincipal(new ClaimsIdentity());
        // A request over HTTP commits: the next test scope starts from a reset.
        MarkCommitted();
        return new HttpClient(server.CreateHandler(context => context.User = caller)) { BaseAddress = server.BaseAddress };
    }

    /// <summary>
    /// Sends a webhook to the receiver of <typeparamref name="TWebhook"/>, signed with the secret the host has for it, as
    /// <see cref="ElarionWebhookTestExtensions.SendWebhookAsync{TWebhook}"/> does. Its handler runs with
    /// <c>Queues.RunDueAsync()</c>.
    /// </summary>
    /// <typeparam name="TWebhook">The record with <c>[WebhookReceiver]</c>.</typeparam>
    /// <param name="body">The body, as the sender writes it.</param>
    /// <param name="id">The id of the webhook, to send one twice; a new one without it.</param>
    /// <param name="account">The account of the sender, for sources that know some.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The answer of the host.</returns>
    public async Task<HttpResponseMessage> SendWebhookAsync<TWebhook>(string body, string? id = null, string? account = null,
        CancellationToken cancellationToken = default) where TWebhook : ReceivedWebhook {
        using var client = CreateClient();
        return await client.SendWebhookAsync<TWebhook>(Services, body, id, account, cancellationToken);
    }

    /// <inheritdoc />
    protected sealed override async ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        var builder = CreateBuilder(database) ?? throw new InvalidOperationException(
            $"{GetType().Name}.CreateBuilder returned no builder.");
        // A builder its subclass also builds without the fixture (a schema test, a missing-port test) adds the test
        // server itself, so that the built host has a server; it is added once.
        if (!builder.Services.Any(static d => d.ServiceType == typeof(IServer) && d.ImplementationType == typeof(TestServer)))
            builder.WebHost.UseTestServer();
        var app = builder.Build();
        try {
            ConfigurePipeline(app);
            await app.StartAsync(cancellationToken);
        }
        catch {
            await app.DisposeAsync();
            throw;
        }

        _app = app;
        return app.Services;
    }

    /// <inheritdoc />
    protected sealed override async ValueTask StopHostAsync() {
        if (_app is null) return;

        try {
            await _app.StopAsync();
        }
        finally {
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
