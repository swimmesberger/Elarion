using Elarion.Sql.Tenancy;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Webhooks;
using Elarion.Sql.PostgreSql;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Jobs;
using Elarion.Tests.SqlTenancy;
using Elarion.WebhookReceivers.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.WebhookReceivers;

/// <summary>Two nodes (spec 0160, SC-003), and the time an answer takes (SC-002).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookReceiverOnceTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0160_FR011_SC003_AThousandWebhooks_EachAtTwoNodesAtOnce_AreHandledOnceEach() {
        await using var first = await ReceiverTestHost.StartAsync(fixture);
        await using var second = await ReceiverTestHost.StartAsync(fixture, peerOf: first);
        const int count = 1000;
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct }, async (index, _) => {
            var body = $"{{\"type\":\"a\",\"data\":{index}}}";
            var answers = await Task.WhenAll(first.SendAsync(first.Signed(body, $"msg_{index}")), second.SendAsync(second.Signed(body, $"msg_{index}")));
            Assert.Equal([200, 200], answers);
        });
        Assert.Equal((count, count), (await first.MessagesAsync(), await first.RememberedAsync()));

        while (await first.MessagesAsync() > 0) await Task.WhenAll(first.RunAsync(), second.RunAsync());
        var handled = first.Probe.Handled.Concat(second.Probe.Handled).Select(static call => call.Webhook.Id).ToList();
        Assert.Equal(count, handled.Count);
        Assert.Equal(count, handled.Distinct().Count());
    }

    /// <summary>A measurement for a quiet machine: <c>-explicit only -method "*SC002*"</c>.</summary>
    [Fact(Explicit = true)]
    public async Task Spec0160_SC002_AWebhookOfTenKilobytes_IsAnsweredInUnderTwentyMilliseconds() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, usesKestrel: true);
        var body = $"{{\"data\":\"{new string('x', 10_000)}\"}}";
        for (var index = 0; index < 50; index++) await host.SendAsync(body, $"warm_{index}");
        var times = new List<double>();
        for (var index = 0; index < 300; index++) {
            var request = host.Signed(body, $"msg_{index}");
            var start = Stopwatch.GetTimestamp();
            Assert.Equal(200, await host.SendAsync(request));
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        times.Sort();
        TestContext.Current.TestOutputHelper!.WriteLine($"median {times[150]:0.0} ms, 95 % {times[285]:0.0} ms");
        Assert.True(times[150] < 20, $"The median was {times[150]:0.0} ms.");
    }
}

/// <summary>Accounts, and one instance that serves several tenants (spec 0160, FR-017 and FR-018).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookReceiverTenantTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private const string Body = """{"type":"payment.succeeded"}""";

    [Fact]
    public async Task Spec0160_FR017_EachAccount_HasItsSecret_AndTheHandlerLearnsWhich() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, static services => services.AddSingleton<IWebhookSources>(new Accounts(false)), settings: []);
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/globex", secret: ReceiverTestHost.OtherSecret)));
        Assert.Equal(401, await host.SendAsync(host.Signed(Body, "msg_2", url: "/webhooks/payments/globex")));
        // Another spelling is another account, or one webhook would be taken once for each.
        Assert.Equal(401, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/ACME")));
        Assert.Equal(401, await host.SendAsync(host.Signed(Body)));
        // Anybody can sign with an empty secret; the library refuses to, so it is done here.
        var forged = host.Signed(Body, "msg_3", url: "/webhooks/payments/empty");
        forged.Headers.Remove("webhook-signature");
        forged.Headers.Add("webhook-signature",
            "v1," + Convert.ToBase64String(HMACSHA256.HashData(Array.Empty<byte>(), Encoding.UTF8.GetBytes($"msg_3.{host.Now.ToUnixTimeSeconds()}.{Body}"))));
        Assert.Equal(401, await host.SendAsync(forged));

        await host.RunAsync();
        Assert.Equal(["acme", "globex"], host.Probe.Handled.Select(static call => call.Webhook.Account).Order());
        Assert.All(host.Probe.Handled, static call => Assert.Null(call.Tenant));
    }

    [Fact]
    public async Task Spec0160_FR018_WithRowsPerTenant_AWebhookIsHandledInTheTenantOfItsAccount() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            services.AddSingleton<IWebhookSources>(new Accounts(true));
        }, settings: []);
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        // The same id of another account is another webhook.
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/globex", secret: ReceiverTestHost.OtherSecret)));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        await host.RunAsync();
        Assert.Equal([("acme", "acme"), ("globex", "globex")], host.Probe.Handled.Select(static call => (call.Webhook.Account!, call.Tenant!)).Order());
    }

    [Fact]
    public async Task Spec0160_FR018_ATenantInAHostWithoutTenants_IsNotStoredWithoutOne() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, static services => services.AddSingleton<IWebhookSources>(new Accounts(true)), settings: []);
        Assert.Equal(503, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        Assert.Contains(host.Log, static line => line.Text.Contains("this host has no tenants"));
        Assert.Equal(0, await host.MessagesAsync());
    }

    [Fact]
    public async Task Spec0160_FR018_FR020_WithAStorePerTenant_AWebhookIsInTheStoreOfItsTenant() {
        await using var fixture = new TenantReceiverHost();
        await fixture.InitializeAsync();
        Assert.SkipWhen(fixture.UnavailableReason is not null, fixture.UnavailableReason ?? "");
        var host = fixture.Host;
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/acme")));
        // A tenant that has no store cannot take one, and the sender comes again.
        Assert.Equal(503, await host.SendAsync(host.Signed(Body, url: "/webhooks/payments/nowhere")));

        await fixture.QueuesIn("globex").RunDueAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(host.Probe.Handled);
        await fixture.QueuesIn("acme").RunDueAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("acme", Assert.Single(host.Probe.Handled).Tenant);
    }

    private sealed class Accounts(bool haveTenants) : IWebhookSources {
        public ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct) {
            return ValueTask.FromResult(account switch {
                "acme" or "nowhere" => new WebhookSource([ReceiverTestHost.Secret]) { TenantId = haveTenants ? account : null },
                "globex" => new WebhookSource([ReceiverTestHost.OtherSecret]) { TenantId = haveTenants ? account : null },
                "empty" => new WebhookSource(["", " "]),
                _ => null
            });
        }
    }

    private sealed class TenantReceiverHost() : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme", "globex") {
        private ReceiverTestHost? _host;

        public ReceiverTestHost Host => _host!;

        protected override async ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var app = ReceiverTestHost.Build(services => {
                services.AddSingleton<ITenantResolver, NoTenantResolver>();
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
                services.AddSingleton<IWebhookSources>(new Accounts(true));
            }, []);
            _host = await ReceiverTestHost.StartAsync(app, database.ConnectionString);
            return app.Services;
        }

        protected override async ValueTask StopHostAsync() {
            if (_host is not null) await _host.DisposeAsync();
        }
    }
}
