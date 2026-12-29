using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.Hosting;
using Elarion.Mail;
using Elarion.Mail.Operations;
using Elarion.Queues;
using Elarion.WebhookReceivers.AspNetCore;
using Elarion.Webhooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Mail;

/// <summary>Who has a mailer, and which host does not start (spec 0158, FR-012 to FR-014, FR-042, FR-056).</summary>
public sealed class MailRegistrationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ElarionDatabaseKind.PostgreSql, true, true)]
    [InlineData(ElarionDatabaseKind.Sqlite, true, true)]
    [InlineData(ElarionDatabaseKind.InMemory, true, false)]
    [InlineData(ElarionDatabaseKind.PostgreSql, false, false)]
    public void FR056_AHostOnASqlDatabase_HasTheMailer_WhenSomethingSendsMails(ElarionDatabaseKind kind, bool sends, bool has) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = kind, ConnectionString = kind == ElarionDatabaseKind.InMemory ? null : "Data Source=unused"
        }), elarion => {
            if (sends) elarion.DeclareUse(ElarionCapability.Mail);
            MailPackageDefaults.Register(elarion);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));

        Assert.Equal(has, builder.Services.Any(static service => service.ServiceType == typeof(IMailer)));
        Assert.Equal(has, builder.Services.Any(static service => service.ServiceType == typeof(QueueWorker)));
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.InMemory, "injects MailBrowser, and no IMailer is registered")]
    [InlineData(ElarionDatabaseKind.Sqlite, null)]
    public void FR048_TheModuleOfTheOperations_NeedsASqlDatabase_AndIsWholeWithOne(ElarionDatabaseKind kind, string? refused) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddLogging();
        builder.Services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        ElarionComposition.Compose(builder, elarion => {
            if (kind == ElarionDatabaseKind.Sqlite) elarion.UseSqlite("Data Source=unused");
            else elarion.UseInMemory();
        }, static elarion => {
            MailModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            MailModuleElarionModuleServices.RecordUses(elarion.Services, false);
            MailPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

        if (refused is not null) {
            Assert.Contains(refused, Assert.Throws<InvalidOperationException>(builder.Build).Message);
            return;
        }

        // Every operation and what it is made of can be resolved: the provider of a host in Development checks it.
        using var app = builder.Build();
        Assert.True(app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IHandler<SendMailAgain, Result<MailSentAgain>>)));
    }

    [Fact]
    public async Task FR042_AHostWithoutAMailService_DoesNotStart_AndLearnsTheSetting() {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(Environments.Production));
        Assert.Contains("Elarion:Mail:Service", refused.Message);
        Assert.Contains("Capture", refused.Message);
    }

    [Fact]
    public async Task FR042_InDevelopment_ItCaptures_AndASettingWins() {
        var provider = await StartAsync(Environments.Development);
        Assert.Equal(MailService.Capture, (await AccountAsync(provider))!.Service);
        provider = await StartAsync(Environments.Development, ("Service", "Resend"), ("ApiKey", "test_key"), ("From", "a@acme.example"));
        Assert.Equal((MailService.Resend, MailReceipts.Poll), ((await AccountAsync(provider))!.Service, (await AccountAsync(provider))!.Receipts));
    }

    [Fact]
    public async Task FR043_InDevelopment_TheLogHasTheTextOfAMail_AndNowhereElse() {
        foreach (var (environment, isThere) in new[] { (Environments.Development, true), (Environments.Production, false) }) {
            var log = new LogLines();
            var provider = Services(environment, log, ("Service", "Capture"));
            await provider.GetRequiredService<CaptureTransport>().SendAsync(new MailAccount { Service = MailService.Capture, Name = "capture" },
                new MailToSend { Id = Guid.CreateVersion7(), To = "ada@example.com", Subject = "New password", Text = "code=s3cr3t", ExpiresAt = default, Confidential = true }, Ct);
            Assert.Equal(isThere, log.All.Any(static line => line.Text.Contains("code=s3cr3t") && line.Text.Contains("ada@example.com")));
        }
    }

    [Theory]
    [InlineData("no sender", "Service", "Resend", "ApiKey", "test_key")]
    [InlineData("no address", "Service", "Relay", "ApiKey", "test_key")]
    [InlineData("no API key", "Service", "Relay", "BaseAddress", "https://relay.example")]
    [InlineData("Elarion:Mail:Service' must be Resend, Relay or Capture", "Service", "Smtp", "ApiKey", "test_key")]
    [InlineData("Elarion:Mail:Service' must be Resend, Relay or Capture", "Service", "Own", "ApiKey", "test_key")]
    [InlineData("Elarion:Mail:BaseAddress' must be", "Service", "Relay", "BaseAddress", "relay.example")]
    [InlineData("Elarion:Mail:KeepDays' must be", "Service", "Capture", "KeepDays", "0")]
    [InlineData("Elarion:Mail:Receipts' must be Poll, Webhook or None", "Service", "Capture", "Receipts", "Push")]
    public async Task FR012_ToFR014_AnUnusableAccount_IsRefusedAtTheStart(string says, string first, string value, string second, string other) {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(Environments.Production, (first, value), (second, other)));
        Assert.Contains(says, refused.Message);
    }

    [Fact]
    public async Task FR031_AHostThatReceivesNoWebhooks_DoesNotStartWithThem() {
        (string, string)[] resend = [("Service", "Resend"), ("ApiKey", "test_key"), ("From", "a@acme.example"), ("Receipts", "Webhook")];
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(Environments.Production, resend));
        Assert.Contains("this host receives no webhooks", refused.Message);
        Assert.Contains("Elarion.WebhookReceivers.AspNetCore", refused.Message);

        // Also where the accounts are the host's own and not known at the start.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IMailAccounts>(static _ => throw new InvalidOperationException("Nobody asks before the first mail."));
        services.AddElarionMail(configure: static options => options.Receipts = MailReceipts.Webhook);
        await using var own = services.BuildServiceProvider();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => StartAsync(own));
    }

    [Fact]
    public async Task FR031_WebhooksSetWhereTheRegistrationDoesNotSeeIt_AreRefused() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionMail(configure: static options => {
            options.Service = MailService.Resend;
            options.ApiKey = "test_key";
            options.From = "a@acme.example";
        });
        services.Configure<MailOptions>(static options => options.Receipts = MailReceipts.Webhook);
        await using var provider = services.BuildServiceProvider();
        Assert.Contains("where the registration does not see it", (await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider))).Message);
    }

    [Theory]
    [InlineData("Relay", "Webhook", true)]
    [InlineData("Resend", "Webhook", true)]
    [InlineData("Resend", "webhook", true)]
    [InlineData("Resend", "Poll", false)]
    [InlineData("Resend", null, false)]
    [InlineData("Capture", "Webhook", false)]
    [InlineData(null, "Webhook", true)]
    public void FR031_TheReceiver_IsThereWithWebhooks_AndOnlyThen(string? service, string? receipts, bool has) {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Elarion:Mail:Service"] = service, ["Elarion:Mail:Receipts"] = receipts
        }).Build();
        services.AddElarionMail(configuration);
        services.AddElarionMail(configuration);
        Assert.Equal(has ? 1 : 0, services.Count(static descriptor => descriptor.ServiceType == typeof(WebhookReceiverDescriptor)));
        Assert.Equal(has ? 1 : 0, services.Count(static descriptor => descriptor.ImplementationInstance is QueueHandlerDescriptor { Name: "webhooks.resend" }));
    }

    [Theory]
    [InlineData("Development", null, false)]
    [InlineData("Development", "Resend", true)]
    // It does not start, for it has no service; which one it is may come from accounts of its own.
    [InlineData("Production", null, true)]
    public async Task FR031_FR042_ADeveloperWithTheSettingsOfProduction_NeedsNoSecretOfResend(string environment, string? service, bool has) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:Mail:Receipts"] = "Webhook", ["Elarion:Mail:Service"] = service });
        builder.Services.AddLogging().AddElarionMail(builder.Configuration);
        Assert.Equal(has, builder.Services.Any(static descriptor => descriptor.ServiceType == typeof(WebhookReceiverDescriptor)));
        if (has) return;

        var provider = builder.Services.BuildServiceProvider();
        await StartAsync(provider);
        Assert.Equal((MailService.Capture, MailReceipts.None), await AccountAsync(provider) is { } account ? (account.Service, account.Receipts) : default);
    }

    [Fact]
    public async Task FR028_OnlyResendSendsWebhooks_AndACapturingHostNeedsNoSettingChanged() {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(new ServiceCollection().AddLogging()
            .AddSingleton<IWebhookReceivers>(new Receivers())
            .AddElarionMail(configure: static options => {
                options.Service = MailService.Relay;
                options.BaseAddress = new Uri("https://relay.example");
                options.ApiKey = "test_key";
                options.Receipts = MailReceipts.Webhook;
            }).BuildServiceProvider()));
        Assert.Contains("only Resend sends such webhooks", refused.Message);

        // A test or a developer sets the service alone, and the rest is that of production.
        var provider = await StartAsync(Environments.Production, ("Service", "Capture"), ("Receipts", "Webhook"));
        Assert.Equal(MailReceipts.None, (await AccountAsync(provider))!.Receipts);
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.PostgreSql, "no IWebhookReceivers is registered")]
    [InlineData(ElarionDatabaseKind.Sqlite, "it does not run on SQLite")]
    public void FR031_AComposedHost_SaysWhichPackageIsMissing(ElarionDatabaseKind kind, string says) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:Mail:Receipts"] = "Webhook" });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase { Kind = kind, ConnectionString = "Data Source=unused" }),
            static elarion => {
                elarion.DeclareUse(ElarionCapability.Mail);
                MailPackageDefaults.Register(elarion);
            }, static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));
        var refused = Assert.Throws<InvalidOperationException>(builder.Build).Message;
        Assert.Contains(says, refused);
        Assert.Contains("Elarion.WebhookReceivers.AspNetCore", refused);
        Assert.Contains("resend", refused);
    }

    [Theory]
    [InlineData("Webhook", true)]
    [InlineData("Poll", false)]
    public void FR031_AComposedHost_ReceivesTheWebhooksOfResend_WhenItsSettingsSaySo(string receipts, bool has) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Elarion:Mail:Receipts"] = receipts, ["Elarion:Mail:Service"] = "Resend" });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, static elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused"
        }), static elarion => {
            // By name, as the generated composition calls them.
            elarion.DeclareUse(ElarionCapability.Mail);
            MailPackageDefaults.Register(elarion);
            WebhookReceiversPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));

        Assert.Equal(has, builder.Services.Any(static service => service.ServiceType == typeof(IWebhookReceivers)));
    }

    [Fact]
    public async Task Spec0155_FR013_WhatTheHostSetInCode_AndItsSettings_BothCount() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Elarion:Mail:Service"] = "Resend", ["Elarion:Mail:ApiKey"] = "test_key", ["Elarion:Mail:From"] = "a@acme.example"
        });
        builder.Services.AddLogging();
        builder.Services.AddElarionMail(configure: static options => options.KeepDays = 90);
        ElarionComposition.Compose(builder, static elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = ElarionDatabaseKind.Sqlite, ConnectionString = "Data Source=unused"
        }), static elarion => {
            elarion.DeclareUse(ElarionCapability.Mail);
            MailPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));

        await using var provider = builder.Services.BuildServiceProvider();
        Assert.Equal((MailService.Resend, "test_key"), await AccountAsync(provider) is { } account ? (account.Service, account.ApiKey) : default);
        Assert.Equal(90, provider.GetRequiredService<IOptionsMonitor<MailOptions>>().CurrentValue.KeepDays);
        Assert.Single(builder.Services, static service => service.ServiceType == typeof(IMailer));
    }

    private sealed class Receivers : IWebhookReceivers {
        public string Path => "/webhooks";
        public IReadOnlyList<WebhookReceiverDescriptor> All => [];
    }

    [Fact]
    public async Task FR040_AHostWithATransportOfItsOwn_NeedsNoSetting() {
        var provider = Services(Environments.Production, new LogLines(), []);
        Assert.Null(await AccountAsync(provider));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionMail();
        services.AddScoped<IMailTransport>(static _ => throw new InvalidOperationException("It is not made to find out whether it is there."));
        await using var own = services.BuildServiceProvider();
        await StartAsync(own);
        Assert.Equal((MailService.Own, MailReceipts.None), ((await AccountAsync(own))!.Service, (await AccountAsync(own))!.Receipts));
    }

    [Fact]
    public async Task AChangedSetting_AppliesToTheNextMail_AndTheKeyNamesAnAccountWithoutAName() {
        var source = new Dictionary<string, string?> {
            ["Elarion:Mail:Service"] = "Resend", ["Elarion:Mail:ApiKey"] = "test_key", ["Elarion:Mail:From"] = "a@acme.example"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(source).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionMail(configuration, static options => options.KeepDays = 90);
        // A second call, as when the package registered it and the host sets an option.
        services.AddElarionMail(configure: static options => options.ReplyTo = "office@acme.example");
        await using var provider = services.BuildServiceProvider();
        var before = (await AccountAsync(provider))!;
        Assert.Equal(("office@acme.example", 90), (before.ReplyTo, provider.GetRequiredService<IOptionsMonitor<MailOptions>>().CurrentValue.KeepDays));
        Assert.DoesNotContain("test_key", before.Name);
        Assert.Single(provider.GetServices<IHostedService>().OfType<MailUpkeep>());

        configuration["Elarion:Mail:ApiKey"] = "another_key";
        configuration.Reload();
        var after = (await AccountAsync(provider))!;
        Assert.Equal("another_key", after.ApiKey);
        Assert.NotEqual(before.Name, after.Name);
        configuration["Elarion:Mail:Account"] = "acme";
        configuration.Reload();
        Assert.Equal("acme", (await AccountAsync(provider))!.Name);
    }

    private static async Task<ServiceProvider> StartAsync(string environment, params (string Key, string Value)[] settings) {
        var provider = Services(environment, new LogLines(), settings);
        await StartAsync(provider);
        return provider;
    }

    private static Task StartAsync(ServiceProvider provider) {
        return provider.GetServices<IHostedService>().OfType<MailStart>().Single().StartAsync(Ct);
    }

    private static ServiceProvider Services(string environment, LogLines log, params (string Key, string Value)[] settings) {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment(environment));
        services.AddElarionMail(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(static s => "Elarion:Mail:" + s.Key, static s => (string?)s.Value)).Build());
        return services.BuildServiceProvider();
    }

    private static async Task<MailAccount?> AccountAsync(ServiceProvider provider) {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMailAccounts>().GetAsync(Ct);
    }

    private sealed class HostingEnvironment(string name) : IHostEnvironment {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Elarion.Tests";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
