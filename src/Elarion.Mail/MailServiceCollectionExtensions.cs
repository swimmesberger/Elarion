using System.Net;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Queues;
using Elarion.CommitNotices;
using Elarion.Mail;
using Elarion.Mail.Migrations;
using Elarion.Mail.Operations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers mail (spec 0158, ADR-0311).</summary>
public static class MailServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IMailer"/> on the host's SQL database, the consumers that send the mails and follow their receipts, and the
    /// migration stream <c>Elarion.Mail</c> that creates their tables, in the store of the tenant under a store per tenant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host composed with <c>AddElarion</c> that names its SQL database has this by referencing the package. Any other registers its
    /// database and runs the migration plan (<c>AddElarionMigrations</c>). A repeated call adds its options to those of the first.
    /// </para>
    /// <para>
    /// A mail is a message of the queue <c>mail.send</c>, so this adds the queues (<c>AddElarionQueues()</c>), and at least one node has to
    /// run their worker.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionMail(builder.Configuration, options =&gt; options.KeepDays = 90);
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <see cref="MailOptions.SectionName"/> wins over <paramref name="configure"/> and is read again
    /// when it changes.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionMail(this IServiceCollection services, IConfiguration? configuration = null,
        Action<MailOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var section = configuration?.GetSection(MailOptions.SectionName);
        var options = services.AddOptions<MailOptions>();
        if (configure is not null) options.Configure(configure);
        if (section is not null) {
            options.Configure(o => o.ReadFrom(section));
            services.AddSingleton<IOptionsChangeTokenSource<MailOptions>>(new MailOptionsChangeTokenSource(section));
        }

        // Each call can say it, since a repeated one adds its options.
        if (MailOptions.TakesWebhooks(section, configure, new MailEnvironment(EnvironmentOf(services)).CapturesByDefault)
            && services.All(static descriptor => descriptor.IsKeyedService || !ReferenceEquals(descriptor.ImplementationInstance, ResendReceiver.Receiver))) {
            services.AddSingleton(ResendReceiver.Receiver);
            services.AddSingleton(ResendReceiver.Consumer);
            // A composed host says which package is missing, as for a receiver of a module.
            services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.WebhookReceivers, Module = ResendReceiver.Receiver.Module, Handler = ResendReceiver.Name
            });
        }

        if (services.Any(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(MailTransports))) return services;

        services.TryAddSingleton(TimeProvider.System);
        services.AddElarionQueues();
        services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(MailEventsJsonContext.Default));
        services.AddHttpClient(MailOptions.HttpClientName, static client => client.Timeout = TimeSpan.FromSeconds(100))
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler {
                // A redirect is no answer of a mail service, and the API key goes nowhere else.
                AllowAutoRedirect = false, UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
                // The trace of the application is nobody else's.
                ActivityHeadersPropagator = null
            })
            .RedactLoggedHeaders(["Authorization"]);

        services.AddSingleton<MailEnvironment>();
        services.AddSingleton<CaptureTransport>();
        services.AddSingleton<MailTransports>();
        services.AddSingleton<MailRestLog>();
        services.AddSingleton<IMailTestSupport, MailTestSupport>();
        services.TryAddScoped<IMailAccounts, ConfiguredMailAccounts>();
        services.AddScoped<CommitNotice>();
        services.AddScoped<MailRecords>();
        services.AddScoped<Mailer>();
        services.TryAddScoped<IMailer>(static provider => provider.GetRequiredService<Mailer>());
        // The operations of the module write into the audit scope, which is inactive in a host without an audit trail.
        services.AddElarionAuditing();
        services.AddScoped<MailBrowser>();
        services.AddScoped<MailRepairs>();
        services.AddSingleton(MailSendLayer.Consumer);
        services.AddSingleton(MailFollowLayer.Consumer);
        services.AddHostedService<MailStart>();
        services.AddSingleton<MailUpkeep>();
        services.AddHostedService(static provider => provider.GetRequiredService<MailUpkeep>());

        StoreDatabase.AddStream(services, MailMigrations.Stream);
        services.AddCodeMigration<MailTablesMigration>();
        services.AddCodeMigration<MailsWithoutTenantMigration>();
        return services;
    }

    // The builders of .NET register it as an instance, before anything else.
    private static IHostEnvironment? EnvironmentOf(IServiceCollection services) {
        return services.LastOrDefault(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IHostEnvironment))
            ?.ImplementationInstance as IHostEnvironment;
    }
}
