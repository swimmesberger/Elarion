using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.AspNetCore;
using Elarion.Hosting;
using Elarion.Queues;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Testing.AspNetCore;
using Elarion.Tests.Jobs;
using Elarion.Tests.Services;
using Elarion.Webhooks;
using Elarion.WebhookReceivers.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.WebhookReceivers;

/// <summary>Which host receives webhooks, and which does not start (spec 0160, FR-003, FR-004 and FR-020).</summary>
public sealed class WebhookReceiverStartTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0160_FR003_AHostOnPostgreSql_ReceivesWhenAModuleHasAReceiver() {
        var builder = Compose(ElarionDatabaseKind.PostgreSql, true);
        Assert.Single(builder.Services, static service => service.ServiceType == typeof(IWebhookReceivers));
        Assert.Contains(builder.Services, static service => service.ServiceType == typeof(IElarionEndpointContributor));
        Assert.Contains(builder.Services, static service => service.ServiceType == typeof(QueueWorker));

        var unused = Compose(ElarionDatabaseKind.PostgreSql, false);
        Assert.DoesNotContain(unused.Services, static service => service.ServiceType == typeof(IWebhookReceivers) || service.ServiceType == typeof(QueueWorker));
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.Sqlite, "it does not run on SQLite")]
    [InlineData(ElarionDatabaseKind.InMemory, "no IWebhookReceivers is registered")]
    public void Spec0160_FR004_FR020_AHostOnAnotherDatabase_DoesNotStart_WithAReceiver(ElarionDatabaseKind kind, string says) {
        var refused = Assert.Throws<InvalidOperationException>(() => Compose(kind, true).Build()).Message;
        Assert.Contains(says, refused);
        Assert.Contains("PaymentWebhook", refused);
        Assert.Contains("Elarion.WebhookReceivers.AspNetCore", refused);
        using var unused = Compose(kind, false).Build();
    }

    [Theory]
    [InlineData("payments", null, "'payments' has no secret")]
    [InlineData("payments", " ", "'payments' has no secret")]
    [InlineData("cards", null, "'cards' has no secret")]
    [InlineData("payments", "plain", "none of Standard Webhooks")]
    [InlineData("payments", "whsec_", "none of Standard Webhooks")]
    // Words that happen to be base64: anybody can guess them.
    [InlineData("payments", "changeme", "at least 24 bytes")]
    [InlineData("payments", "whsec_test", "at least 24 bytes")]
    public async Task Spec0160_FR004_AReceiverThatCouldTellNobodyFromItsSender_RefusesTheStart(string receiver, string? secret, string says) {
        var settings = ReceiverTestHost.Settings;
        settings.Remove("Elarion:WebhookReceivers:payments:Secrets:0");
        settings["Elarion:WebhookReceivers:payments:Secrets"] = ReceiverTestHost.Secret;
        settings[$"Elarion:WebhookReceivers:{receiver}:Secrets"] = secret;
        var refused = await RefusedAsync(settings);
        Assert.Contains(says, refused);
        Assert.Contains($"Elarion:WebhookReceivers:{receiver}:Secrets", refused);
        if (secret is "plain" or "changeme") Assert.DoesNotContain(secret, refused);
    }

    [Fact]
    public async Task Spec0160_FR004_AReceiverWithoutAHandler_RefusesTheStart() {
        Assert.Contains("'payments' has no handler", await RefusedAsync(ReceiverTestHost.Settings, static services => {
            foreach (var queue in services.Where(static service => service.ImplementationInstance is QueueHandlerDescriptor { Name: "webhooks.payments" }).ToList())
                services.Remove(queue);
        }));
    }

    [Fact]
    public async Task Spec0160_FR018_WithAStorePerTenant_TheSecretsOfTheConfiguration_RefuseTheStart() {
        Assert.Contains("has no tenant to store its webhooks in", await RefusedAsync(ReceiverTestHost.Settings, static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On("Host=unused"));
        }));
    }

    [Theory]
    [InlineData("Path", "webhooks")]
    [InlineData("Path", "/")]
    [InlineData("Path", "/web hooks")]
    [InlineData("Path", "/{tenant}/hooks")]
    [InlineData("MaxBodyBytes", "0")]
    [InlineData("MaxBodyBytes", "many")]
    public async Task Spec0160_FR003_AnOptionThatCannotBeUsed_RefusesTheStart(string key, string value) {
        var settings = ReceiverTestHost.Settings;
        settings[$"Elarion:WebhookReceivers:{key}"] = value;
        Assert.Contains($"Elarion:WebhookReceivers:{key}'", await RefusedAsync(settings));
    }

    [Fact]
    public async Task Spec0160_FR002_TwoReceiversOfOneName_InTwoAssemblies_RefuseTheStart() {
        Assert.Contains("'old-payments' is declared by", await RefusedAsync(ReceiverTestHost.Settings, static services =>
            services.AddSingleton(new WebhookReceiverDescriptor {
                Name = "old-payments", Module = "Other", Type = typeof(ForgeWebhook), EnqueueAsync = static (_, _, _) => ValueTask.CompletedTask
            })));
    }

    [Fact]
    public async Task ASecondRegistration_AddsItsOptions_AndNothingElse() {
        await using var app = ReceiverTestHost.Build(static services => {
            services.AddElarionPostgreSql("Host=unused");
            services.AddElarionWebhookReceivers(configure: static options => options.Path = "/hooks/in");
        });
        Assert.Equal("/hooks/in", app.Services.GetRequiredService<IWebhookReceivers>().Path);
        Assert.Single(app.Services.GetServices<IElarionEndpointContributor>());
        Assert.Single(app.Services.GetServices<IHostedService>().OfType<WebhookReceiverStart>());
    }

    private static async Task<string> RefusedAsync(Dictionary<string, string?> settings, Action<IServiceCollection>? configure = null) {
        return (await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            await using var app = ReceiverTestHost.Build(services => {
                services.AddElarionPostgreSql("Host=unused");
                configure?.Invoke(services);
            }, settings);
            await using var host = await ReceiverTestHost.StartAsync(app, "");
        })).Message;
    }

    private static HostApplicationBuilder Compose(ElarionDatabaseKind kind, bool receives) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = kind, ConnectionString = kind == ElarionDatabaseKind.InMemory ? null : "Data Source=unused"
        }), elarion => {
            if (receives)
                elarion.Services.AddSingleton(new ElarionCapabilityUse {
                    Capability = ElarionCapability.WebhookReceivers, Module = "Billing", Handler = "PaymentWebhook"
                });
            WebhookReceiversPackageDefaults.Register(elarion);
        }, static (services, _) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false }));
        return builder;
    }
}

/// <summary>What a host tells about its receivers, and the test support (spec 0160, FR-003, FR-016 and FR-019).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookReceiverSupportTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private const string Body = """{"type":"payment.succeeded"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0160_FR019_ATest_SendsASignedWebhook_WithOneCall() {
        var settings = ReceiverTestHost.Settings;
        settings["Elarion:WebhookReceivers:Path"] = "/hooks";
        await using var host = await ReceiverTestHost.StartAsync(fixture, settings: settings);
        foreach (var id in new[] { null, "msg_1", "msg_1" }) {
            using var answer = await host.Client.SendWebhookAsync<PaymentWebhook>(host.App.Services, Body, id, cancellationToken: Ct);
            Assert.Equal(200, (int)answer.StatusCode);
        }

        await host.RunAsync();
        Assert.Equal(2, host.Probe.Handled.Count);
        Assert.Equal(404, await host.SendAsync(Body, "msg_2"));

        Assert.Contains("GitHubScheme", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.Client.SendWebhookAsync<ForgeWebhook>(host.App.Services, Body, cancellationToken: Ct))).Message);
        Assert.Contains("no secret for the receiver 'payments' and the account 'acme'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.Client.SendWebhookAsync<PaymentWebhook>(host.App.Services, Body, account: "acme", cancellationToken: Ct))).Message);
        Assert.Contains("is no receiver", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.Client.SendWebhookAsync<UnknownWebhook>(host.App.Services, Body, cancellationToken: Ct))).Message);
    }

    private sealed record UnknownWebhook : ReceivedWebhook;

    [Fact]
    public async Task Spec0160_FR016_TheMetrics_CountByReceiverAndReason() {
        using var meters = new MeterCollector(WebhookReceiverTelemetry.MeterName);
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        await host.SendAsync(Body);
        await host.SendAsync(Body);
        await host.SendAsync(host.Signed(Body, secret: ReceiverTestHost.OtherSecret));
        await host.SendAsync(host.Signed(Body, at: host.Now.AddDays(-1)));
        await host.ExecuteAsync("DROP TABLE elarion_queue_messages");
        await host.SendAsync(Body, "msg_2");

        // Other tests count into the same meter.
        foreach (var (outcome, reason) in new[] { ("stored", null), ("repeated", null), ("refused", "signature"), ("refused", "time"), ("failed", (string?)null) })
            Assert.Contains(meters.Measurements, one => one.InstrumentName == "elarion.webhook_receivers.calls"
                                                        && one.HasTag("elarion.webhook_receivers.receiver", "payments")
                                                        && one.HasTag("elarion.webhook_receivers.outcome", outcome)
                                                        && (reason is null
                                                            ? !one.Tags.ContainsKey("elarion.webhook_receivers.reason")
                                                            : one.HasTag("elarion.webhook_receivers.reason", reason)));
    }
}
