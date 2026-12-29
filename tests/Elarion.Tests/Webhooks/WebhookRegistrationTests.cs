using System.Net;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Webhooks;
using Elarion.DataProtection;
using Elarion.Hosting;
using Elarion.Queues;
using Elarion.Tests.Protection;
using Elarion.Webhooks;
using Elarion.Webhooks.GuardedHttp;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>Who can publish webhook events, and which host does not start (spec 0159, FR-006, FR-010, FR-026 and FR-038).</summary>
public sealed class WebhookRegistrationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0159_FR038_AHostOnPostgreSql_HasThePublisher_WhenSomethingSendsWebhooks() {
        var builder = Compose(ElarionDatabaseKind.PostgreSql, uses: true);
        Assert.Single(builder.Services, static service => service.ServiceType == typeof(IWebhookPublisher));
        Assert.Contains(builder.Services, static service => service.ServiceType == typeof(QueueWorker));
        // The secret of an endpoint needs it, and no module of the application has to say so.
        Assert.Contains(builder.Services, static service => service.ServiceType == typeof(IColumnProtector));

        var unused = Compose(ElarionDatabaseKind.PostgreSql, uses: false);
        Assert.DoesNotContain(unused.Services, static service => service.ServiceType == typeof(IWebhookPublisher) || service.ServiceType == typeof(QueueWorker));
    }

    [Fact]
    public void Spec0155_FR013_WhatTheHostSetInCode_AndItsSettings_BothCount() {
        var builder = Compose(ElarionDatabaseKind.PostgreSql, uses: true, configure: static builder => {
            builder.Configuration.AddInMemoryCollection([KeyValuePair.Create("Elarion:Webhooks:KeepDays", (string?)"7")]);
            builder.Services.AddElarionWebhooks(configure: static options => options.MaxEndpoints = 50);
        });
        var options = Assert.Single(builder.Services, static service => service.ServiceType == typeof(WebhooksOptions)).ImplementationInstance as WebhooksOptions;
        Assert.Equal((50, 7), (options!.MaxEndpoints, options.KeepDays));
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.Sqlite, "it does not run on SQLite")]
    [InlineData(ElarionDatabaseKind.InMemory, "sends webhooks, and no IWebhookPublisher is registered")]
    public void Spec0159_FR006_FR038_AHostOnAnotherDatabase_DoesNotStart_WhenAModulePublishes(ElarionDatabaseKind kind, string says) {
        Assert.Contains(says, Assert.Throws<InvalidOperationException>(() => Compose(kind, uses: true).Build()).Message);
        using var unused = Compose(kind, uses: false).Build();
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.Sqlite)]
    [InlineData(ElarionDatabaseKind.InMemory)]
    public void Spec0159_FR033_FR038_AHostOnAnotherDatabase_DoesNotStart_WithTheOperationsOfTheModule(ElarionDatabaseKind kind) {
        var refused = Assert.Throws<InvalidOperationException>(() => Compose(kind, uses: false, hasOperations: true).Build()).Message;
        Assert.Contains("DeleteWebhookEndpointHandler", refused);
        Assert.Contains("UsePostgreSql", refused);
    }

    [Theory]
    [InlineData("MaxEndpoints", "0", "Elarion:Webhooks:MaxEndpoints' must be a whole number from 1")]
    [InlineData("KeepDays", "many", "Elarion:Webhooks:KeepDays' must be a whole number from 1")]
    [InlineData("MaxConcurrentDeliveries", "-1", "Elarion:Webhooks:MaxConcurrentDeliveries' must be a whole number from 1")]
    [InlineData("AllowedPorts:0", "https", "Elarion:Webhooks:AllowedPorts' must be a list of ports")]
    [InlineData("AllowedPorts", "443,70000", "Elarion:Webhooks:AllowedPorts' must be a list of ports")]
    [InlineData("AllowedNetworks:0", "10.0.0.0/40", "'10.0.0.0/40' is none")]
    [InlineData("AllowedNetworks", "intranet", "'intranet' is none")]
    [InlineData("AllowHttp", "true", "Elarion:Webhooks:AllowHttp' must be false outside Development")]
    [InlineData("AllowHttp", "yes", "Elarion:Webhooks:AllowHttp' must be true or false")]
    [InlineData("Proxy", "proxy:3128", "Elarion:Webhooks:Proxy' must be an absolute http or https URL")]
    public async Task Spec0159_FR026_AnOptionThatCannotBeUsed_IsRefusedAtTheStart(string key, string value, string says) {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
            await using var provider = Services(Environments.Production, (key, value));
            await StartAsync(provider);
        });
        Assert.Contains(says, refused.Message);
        Assert.DoesNotContain("proxy:3128", refused.Message);
    }

    [Fact]
    public async Task Spec0159_FR026_FR027_TheConfiguration_AllowsNetworksPortsAndAProxy_AndHttpInDevelopment() {
        await using var provider = Services(Environments.Development, ("AllowedNetworks", "10.20.0.0/16, fd00::/8"), ("AllowedPorts:0", "443"), ("AllowedPorts:1", "8443"),
            ("AllowHttp", "true"), ("Proxy", "http://proxy.example:3128"));
        await StartAsync(provider);
        var rules = provider.GetRequiredService<GuardedHttpRules>();
        Assert.True(rules.Allows(IPAddress.Parse("10.20.1.1")));
        Assert.True(rules.Allows(IPAddress.Parse("fd00::1")));
        Assert.False(rules.Allows(IPAddress.Parse("10.21.1.1")));
        Assert.Null(rules.Check(new Uri("https://acme.example:8443/")));
        Assert.Null(rules.Check(new Uri("http://acme.example/")));
        Assert.Equal("proxy.example", rules.Proxy!.Host);
    }

    [Fact]
    public async Task Spec0159_FR010_AHostThatProtectsNoColumns_DoesNotStart_WhenItHasAnEvent() {
        await using var without = Services(Environments.Production, protects: false, hasEvents: false);
        await StartAsync(without);
        await using var provider = Services(Environments.Production, protects: false);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));
        Assert.Contains("Elarion.DataProtection", refused.Message);
    }

    [Fact]
    public async Task Spec0159_FR002_TwoEventsOfOneName_InTwoAssemblies_RefuseTheStart() {
        var services = Collection(Environments.Production, true, true);
        services.AddSingleton(new WebhookEventType { Name = "invoice.paid", Module = "Other", Type = typeof(string), Requirements = default });
        await using var provider = services.BuildServiceProvider();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));
        Assert.Contains("'invoice.paid' is declared by", refused.Message);
    }

    [Fact]
    public async Task ASecondRegistration_AddsItsOptions_AndNothingElse() {
        var services = Collection(Environments.Production, true, true);
        services.AddElarionWebhooks(configure: static options => options.MaxEndpoints = 50);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(50, provider.GetRequiredService<WebhooksOptions>().MaxEndpoints);
        Assert.Single(provider.GetServices<IHostedService>().OfType<WebhookUpkeep>());
    }

    private static HostApplicationBuilder Compose(ElarionDatabaseKind kind, bool uses, bool hasOperations = false,
        Action<HostApplicationBuilder>? configure = null) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        configure?.Invoke(builder);
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = kind, ConnectionString = kind == ElarionDatabaseKind.InMemory ? null : "Data Source=unused"
        }), elarion => {
            if (uses)
                elarion.Services.AddSingleton(new ElarionCapabilityUse { Capability = ElarionCapability.Webhooks, Module = "Billing", Handler = "PublishInvoicePaid" });
            if (hasOperations) {
                WebhooksModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
                WebhooksModuleElarionModuleServices.RecordUses(elarion.Services, false);
            }

            WebhooksPackageDefaults.Register(elarion);
            DataProtectionPackageDefaults.Register(elarion);
        }, static (services, _) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false }));
        return builder;
    }

    private static ServiceProvider Services(string environment, params (string Key, string Value)[] settings) {
        return Collection(environment, true, true, settings).BuildServiceProvider();
    }

    private static ServiceProvider Services(string environment, bool protects, bool hasEvents = true) {
        return Collection(environment, protects, hasEvents).BuildServiceProvider();
    }

    private static ServiceCollection Collection(string environment, bool protects, bool hasEvents, params (string Key, string Value)[] settings) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = environment });
        if (protects) services.AddSingleton<IColumnProtector>(ProtectionTestKeys.Ephemeral());
        if (hasEvents) WebhookTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionWebhooks(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(static setting => KeyValuePair.Create("Elarion:Webhooks:" + setting.Key, (string?)setting.Value))).Build());
        return services;
    }

    private static Task StartAsync(IServiceProvider provider) {
        return provider.GetServices<IHostedService>().OfType<WebhookStart>().Single().StartAsync(Ct);
    }
}
