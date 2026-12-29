using System.Collections.Concurrent;
using System.Net;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.Tests.Infrastructure;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StandardWebhooks;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>Two nodes with their workers on the system's clock, and twenty customers whose servers are down or slow (spec 0159).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookLoadTests(WebhookFixture fixture) : IClassFixture<WebhookFixture> {
    private const int Bad = 20;
    private const int Backlog = 1000;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0159_FR015_FR018_SC002_SC003_TwentyEndpointsThatAreDownOrSlow_DoNotDelayTheEventsOfAnotherOne() {
        var servers = new WebhookServers(TimeProvider.System);
        var arrived = new ConcurrentDictionary<string, DateTimeOffset>();
        servers.During = request => {
            if (request.Host == "good.example") arrived.TryAdd(request.Body, TimeProvider.System.GetUtcNow());
            return Task.CompletedTask;
        };
        await using var first = await StartNodeAsync(servers, null);
        await using var second = await StartNodeAsync(servers, first.Host);
        for (var number = 0; number < Bad; number++) {
            servers.Always($"bad{number}.example", new WebhookBehavior { Takes = TimeSpan.FromSeconds(number % 2 == 0 ? 14 : 60) });
            await first.AddAsync($"bad{number}.example", "client.renamed");
        }

        var good = await first.AddAsync("good.example");
        await first.InScopeAsync(async services => {
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            var publisher = services.GetRequiredService<IWebhookPublisher>();
            for (var number = 0; number < Backlog; number++) await publisher.PublishAsync(new ClientRenamedWebhook($"{number}"), Ct);
            await work.CommitAsync(Ct);
        });

        WebhookTestHost[] nodes = [first, second];
        foreach (var node in nodes)
            foreach (var service in node.Host.Services.GetServices<IHostedService>()) await service.StartAsync(Ct);
        var committed = new List<(string Number, DateTimeOffset At)>();
        try {
            // The first twenty seconds are the worst: every one of the twenty is called for the first time.
            for (var number = 0; number < 40; number++) {
                await nodes[number % 2].PublishAsync($"{number}");
                committed.Add(($"{number}", TimeProvider.System.GetUtcNow()));
                await Task.Delay(500, Ct);
            }

            var until = TimeProvider.System.GetUtcNow() + TimeSpan.FromSeconds(16);
            while (arrived.Count < committed.Count && TimeProvider.System.GetUtcNow() < until) await Task.Delay(100, Ct);
        }
        finally {
            foreach (var node in nodes)
                foreach (var service in node.Host.Services.GetServices<IHostedService>().Reverse()) await service.StopAsync(CancellationToken.None);
        }

        var took = committed.Select(sent => arrived.Single(got => got.Key.Contains($"\"number\":\"{sent.Number}\"")).Value - sent.At).Order().ToList();
        Assert.True(took[took.Count / 2] < TimeSpan.FromSeconds(1), $"The median is {took[took.Count / 2]}.");
        Assert.True(took[^1] < TimeSpan.FromSeconds(15), $"The longest is {took[^1]}.");

        // One call at a time for each, over both nodes, with a rest after a slow one: 14 or 15 seconds and 42 more.
        for (var number = 0; number < Bad; number++) Assert.Single(servers.At($"bad{number}.example"));
        // The library of Standard Webhooks takes each as it came, without a setting.
        var webhook = new Webhook(good.Secret);
        foreach (var request in servers.At("good.example"))
            webhook.Verify(request.Body, new WebHeaderCollection {
                ["webhook-id"] = request.Id, ["webhook-timestamp"] = $"{request.Time}", ["webhook-signature"] = request.Signature
            });
    }

    private async Task<WebhookTestHost> StartNodeAsync(WebhookServers servers, StoreTestHost? peer) {
        var plan = WebhookTestHost.Plan(time: TimeProvider.System, runsWorker: true, shared: servers);
        // Both nodes open the secrets with one key, as nodes with a shared key ring do.
        void Configure(IServiceCollection services) {
            plan.Configure(services);
            services.AddSingleton(Protector);
            services.AddElarionWebhooks(configure: static options => options.MaxEndpoints = Bad + 1);
        }

        var host = peer is null ? await fixture.CreateHostAsync(StoreHost.Sql, Configure) : fixture.CreatePeer(peer, Configure);
        return new WebhookTestHost(host, plan.Clock, plan.Servers, plan.Names, plan.Log);
    }

    private Elarion.Abstractions.Protection.IColumnProtector Protector { get; } = Protection.ProtectionTestKeys.Ephemeral();
}
