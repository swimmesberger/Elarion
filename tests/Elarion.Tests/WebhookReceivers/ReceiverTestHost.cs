using System.Net.Http.Headers;
using System.Text;
using Elarion.AspNetCore;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Mail;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.WebhookReceivers;

public sealed class ReceiverFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) { }
}

/// <summary>A web host that receives webhooks on the test's clock, and whose messages a test runs.</summary>
internal sealed class ReceiverTestHost(WebApplication app, HttpClient client, string connectionString) : IAsyncDisposable {
    // Those of the documentation of Standard Webhooks, and one more.
    public const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    public const string OtherSecret = "whsec_c2VjcmV0IG9mIHNvbWVib2R5IGVsc2Uh";
    public const string ForgeSecret = "It's a Secret to Everybody";
    public const string CardSecret = "whsec_a secret that is used as it is written";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WebApplication App => app;
    public HttpClient Client => client;
    public string ConnectionString => connectionString;
    public FakeTimeProvider Clock => app.Services.GetRequiredService<FakeTimeProvider>();
    public ReceiverProbe Probe => app.Services.GetRequiredService<ReceiverProbe>();
    public IReadOnlyList<(LogLevel Level, string Text)> Log => app.Services.GetRequiredService<LogLines>().All;
    public DateTimeOffset Now => Clock.GetUtcNow();

    /// <summary>The settings of a host with a secret for each receiver.</summary>
    public static Dictionary<string, string?> Settings => new() {
        ["Elarion:WebhookReceivers:payments:Secrets:0"] = Secret,
        ["Elarion:WebhookReceivers:forge:Secrets"] = ForgeSecret,
        ["Elarion:WebhookReceivers:cards:Secrets"] = CardSecret
    };

    public static async Task<ReceiverTestHost> StartAsync(ReceiverFixture fixture, Action<IServiceCollection>? configure = null,
        Dictionary<string, string?>? settings = null, ReceiverTestHost? peerOf = null, bool usesKestrel = false, bool runsWorker = false,
        FakeTimeProvider? clock = null, bool hasModule = true) {
        var connectionString = peerOf?.ConnectionString ?? await fixture.CreateDatabaseAsync(Ct);
        var app = Build(services => {
            services.AddElarionPostgreSql(connectionString);
            configure?.Invoke(services);
        }, settings, usesKestrel, runsWorker, peerOf?.Clock ?? clock, hasModule);
        if (peerOf is null) await app.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        return await StartAsync(app, connectionString);
    }

    public static async Task<ReceiverTestHost> StartAsync(WebApplication app, string connectionString) {
        foreach (var contributor in app.Services.GetServices<IElarionEndpointContributor>()) contributor.Map(app);
        await app.StartAsync(Ct);
        var client = app.Services.GetRequiredService<IServer>() is TestServer
            ? app.GetTestClient()
            : new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        return new ReceiverTestHost(app, client, connectionString);
    }

    /// <summary>The host without its database, which <paramref name="configure"/> registers.</summary>
    public static WebApplication Build(Action<IServiceCollection> configure, Dictionary<string, string?>? settings = null, bool usesKestrel = false,
        bool runsWorker = false, FakeTimeProvider? clock = null, bool hasModule = true) {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings ?? Settings);
        if (usesKestrel) builder.WebHost.UseUrls("http://127.0.0.1:0");
        else builder.WebHost.UseTestServer();
        var log = new LogLines();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(log);
        var services = builder.Services;
        services.AddSingleton(log);
        services.AddSingleton(clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero)));
        services.AddSingleton<TimeProvider>(static provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<ReceiverProbe>();
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionQueues(configure: options => options.RunWorker = runsWorker);
        if (hasModule) ReceiverTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionWebhookReceivers(builder.Configuration);
        configure(services);
        return builder.Build();
    }

    /// <summary>A request signed by the library of Standard Webhooks, not by the code under test.</summary>
    public HttpRequestMessage Signed(string body, string id = "msg_1", string? secret = null, DateTimeOffset? at = null, string url = "/webhooks/payments",
        string prefix = "webhook-") {
        var time = at ?? Now;
        var request = Request(url, body);
        request.Headers.Add(prefix + "id", id);
        request.Headers.Add(prefix + "timestamp", time.ToUnixTimeSeconds().ToString());
        request.Headers.Add(prefix + "signature", new StandardWebhooks.Webhook(secret ?? Secret).Sign(id, time, body));
        return request;
    }

    public static HttpRequestMessage Request(string url, string body) {
        return new HttpRequestMessage(HttpMethod.Post, url) {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
        };
    }

    public async Task<int> SendAsync(HttpRequestMessage request) {
        using (request)
        using (var answer = await client.SendAsync(request, Ct))
            return (int)answer.StatusCode;
    }

    public Task<int> SendAsync(string body, string id = "msg_1") {
        return SendAsync(Signed(body, id));
    }

    /// <summary>Runs what is due, of the queue as the worker would.</summary>
    public async Task<IReadOnlyList<QueueCallReport>> RunAsync() {
        return await app.Services.GetRequiredService<IQueueTestSupport>().RunDueAsync(app.Services.GetRequiredService<IServiceScopeFactory>(), 1000, Ct);
    }

    public async Task<long> CountAsync(string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
    }

    public Task<long> MessagesAsync() {
        return CountAsync("SELECT count(*) FROM elarion_queue_messages");
    }

    /// <summary>How many ids are remembered. A receiver with a former name has a row for each name.</summary>
    public Task<long> RememberedAsync() {
        return CountAsync("SELECT count(DISTINCT key) FROM elarion_idempotency_keys");
    }

    public async Task ExecuteAsync(string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync() {
        client.Dispose();
        await app.DisposeAsync();
    }
}
