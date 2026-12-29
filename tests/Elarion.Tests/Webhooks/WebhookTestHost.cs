using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Webhooks;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Mail;
using Elarion.Tests.Protection;
using Elarion.Webhooks;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Webhooks;

public sealed class WebhookFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) { }
}

/// <summary>A request a server of a customer got.</summary>
internal sealed record WebhookRequest(string Host, string Id, long Time, string Signature, string Body, DateTimeOffset At) {
    /// <summary>Whether one of the signatures is that of the secret, made by the library of Standard Webhooks.</summary>
    public bool IsSignedBy(string secret) {
        return Signature.Split(' ').Contains(new StandardWebhooks.Webhook(secret).Sign(Id, DateTimeOffset.FromUnixTimeSeconds(Time), Body));
    }
}

/// <summary>What a server does with a request.</summary>
internal sealed record WebhookBehavior(int Status = 200) {
    public TimeSpan Takes { get; init; }
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>What is thrown instead of an answer.</summary>
    public Exception? Throws { get; init; }

    public static WebhookBehavior NoConnection { get; } = new() {
        Throws = new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
    };
}

/// <summary>The servers of all customers, by the name in the URL.</summary>
internal sealed class WebhookServers(TimeProvider clock) : HttpMessageHandler {
    private readonly ConcurrentQueue<WebhookRequest> _requests = new();
    private readonly ConcurrentDictionary<string, WebhookBehavior> _always = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<WebhookBehavior>> _next = new();

    /// <summary>Runs while the call is on its way.</summary>
    public Func<WebhookRequest, Task>? During { get; set; }

    public IReadOnlyList<WebhookRequest> All => [.. _requests];

    public IReadOnlyList<WebhookRequest> At(string host) {
        return [.. _requests.Where(request => request.Host == host)];
    }

    public void Always(string host, WebhookBehavior behavior) {
        _always[host] = behavior;
    }

    public void Next(string host, params WebhookBehavior[] behaviors) {
        foreach (var behavior in behaviors) _next.GetOrAdd(host, static _ => new ConcurrentQueue<WebhookBehavior>()).Enqueue(behavior);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken) {
        var host = message.RequestUri!.Host;
        var request = new WebhookRequest(host, Header("webhook-id"), long.Parse(Header("webhook-timestamp")), Header("webhook-signature"),
            Encoding.UTF8.GetString(await message.Content!.ReadAsByteArrayAsync(cancellationToken)), clock.GetUtcNow());
        _requests.Enqueue(request);
        if (During is { } during) await during(request);
        var behavior = _next.TryGetValue(host, out var next) && next.TryDequeue(out var one) ? one : _always.GetValueOrDefault(host) ?? new WebhookBehavior();
        if (behavior.Takes > TimeSpan.Zero) {
            // On the test's clock at once, on the system's by waiting.
            if (clock is FakeTimeProvider fake) fake.Advance(behavior.Takes);
            else await Task.Delay(behavior.Takes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (behavior.Throws is { } failure) throw failure;

        var answer = new HttpResponseMessage((HttpStatusCode)behavior.Status) { Content = new StringContent("<h1>An answer nobody may read</h1>") };
        if (behavior.RetryAfter is { } wait) answer.Headers.TryAddWithoutValidation("Retry-After", ((int)wait.TotalSeconds).ToString());
        return answer;

        string Header(string name) {
            return Assert.Single(message.Headers.GetValues(name));
        }
    }
}

/// <summary>The names of the tests: every one is public, but those a test says otherwise of.</summary>
internal sealed class WebhookNames : INameResolver {
    public ConcurrentDictionary<string, string?> Addresses { get; } = new();

    public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) {
        return Task.FromResult(Addresses.TryGetValue(name, out var address)
            ? address is null ? throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound) : new[] { IPAddress.Parse(address) }
            : [IPAddress.Parse("93.184.215.14")]);
    }
}

/// <summary>A host that sends webhooks to stand-ins, whose messages a test runs, on the test's clock.</summary>
internal sealed class WebhookTestHost(StoreTestHost host, TimeProvider clock, WebhookServers servers, WebhookNames names, LogLines log) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public FakeTimeProvider Clock => (FakeTimeProvider)clock;
    public WebhookServers Servers => servers;
    public WebhookNames Names => names;
    public StoreTestHost Host => host;
    public DateTimeOffset Now => clock.GetUtcNow();
    public IReadOnlyList<WebhookEndpointDisabled> Disabled =>
        [.. host.Services.GetRequiredService<RecordedEvents>().All.OfType<WebhookEndpointDisabled>()];
    public IEnumerable<string> Log => log.All.Select(static line => line.Text);

    public static async Task<WebhookTestHost> StartAsync(WebhookFixture fixture, Action<IServiceCollection>? configure = null, TimeProvider? time = null,
        bool runsWorker = false) {
        var (add, clock, servers, names, log) = Plan(configure, time, runsWorker);
        return new WebhookTestHost(await fixture.CreateHostAsync(StoreHost.Sql, add), clock, servers, names, log);
    }

    /// <summary>The registrations of a host whose customers are stand-ins.</summary>
    public static (Action<IServiceCollection> Configure, TimeProvider Clock, WebhookServers Servers, WebhookNames Names, LogLines Log) Plan(
        Action<IServiceCollection>? configure = null, TimeProvider? time = null, bool runsWorker = false, WebhookServers? shared = null) {
        var clock = time ?? new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero));
        var servers = shared ?? new WebhookServers(clock);
        var names = new WebhookNames();
        var log = new LogLines();
        return (services => {
            services.AddSingleton(clock);
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
            services.AddSingleton<RecordedEvents>();
            services.AddScoped<IIntegrationEventBus, RecordingBus>();
            services.AddElarionQueues(configure: options => options.RunWorker = runsWorker);
            services.AddSingleton<IColumnProtector>(ProtectionTestKeys.Ephemeral());
            WebhookTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            services.AddSingleton<INameResolver>(names);
            services.AddElarionWebhooks();
            services.AddSingleton(provider => new GuardedHttpClient(provider.GetRequiredService<GuardedHttpRules>(), servers, clock));
            configure?.Invoke(services);
        }, clock, servers, names, log);
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work) {
        await using var scope = host.CreateScope();
        return await work(scope.Services);
    }

    public Task InScopeAsync(Func<IServiceProvider, Task> work) {
        return InScopeAsync(async services => {
            await work(services);
            return true;
        });
    }

    /// <summary>Creates an endpoint at a server of this name.</summary>
    public async Task<WebhookEndpointWithSecret> AddAsync(string server, params string[] types) {
        var created = await InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>()
            .CreateAsync(new WebhookEndpointInput($"https://{server}/hook", server, types.Length == 0 ? ["invoice.paid"] : types), Ct));
        Assert.True(created.IsSuccess, created.IsSuccess ? null : created.Error.Message);
        return created.Value;
    }

    public Task PublishAsync(string number = "17") {
        return InScopeAsync(services => services.GetRequiredService<IWebhookPublisher>().PublishAsync(Paid(number), Ct).AsTask());
    }

    public static InvoicePaidWebhook Paid(string number = "17") {
        return new InvoicePaidWebhook {
            InvoiceId = Guid.Parse("0193f2c4-7a31-7c55-9d0e-6b1f4f0a2b11"), Number = number, PaidAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero)
        };
    }

    /// <summary>Runs what is due, of the queue as the worker would.</summary>
    public async Task<IReadOnlyList<QueueCallReport>> RunAsync(int maxCalls = 1000) {
        return await host.Services.GetRequiredService<IQueueTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), maxCalls, Ct);
    }

    /// <summary>Moves the clock in steps, and runs what is due after each.</summary>
    public async Task PassAsync(TimeSpan time, TimeSpan? step = null) {
        for (var passed = TimeSpan.Zero; passed < time; passed += step ?? time) {
            Clock.Advance(step ?? time);
            await RunAsync();
        }
    }

    public async Task<WebhookEndpointRow> EndpointAsync(Guid id) {
        return (await InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>().FindAsync(id, Ct)))!;
    }

    /// <summary>The deliveries of an endpoint, the oldest first.</summary>
    public Task<List<WebhookDeliveryRow>> DeliveriesAsync(Guid endpointId) {
        return InScopeAsync(services => services.GetRequiredService<ISqlSession>()
            .QueryAsync<WebhookDeliveryRow>($"{WebhookDeliveryRow.Select} WHERE endpoint_id = {endpointId} ORDER BY created_at, id", Ct));
    }

#pragma warning disable ELSQL042 // A statement of the tests, not of a user.
    public Task<int> ExecuteAsync(string sql) {
        return InScopeAsync(services => services.GetRequiredService<ISqlSession>().ExecuteAsync($"{SqlStatement.Verbatim(sql)}", Ct));
    }

    public Task<long> CountAsync(string sql) {
        return InScopeAsync(services => services.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"{SqlStatement.Verbatim(sql)}", Ct))!;
    }
#pragma warning restore ELSQL042

    public ValueTask DisposeAsync() {
        return host.DisposeAsync();
    }
}
