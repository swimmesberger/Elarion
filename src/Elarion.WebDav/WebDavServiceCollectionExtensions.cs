using Elarion.ConfigurationSections;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the WebDAV core (ADR-0111).</summary>
public static class WebDavServiceCollectionExtensions {
    /// <summary>
    /// Registers the <see cref="DavDispatcher"/> with <see cref="WebDavOptions"/>, which it reads from the
    /// <see cref="WebDavOptions.SectionName"/> section of the host's configuration and validates when the host starts.
    /// Binding is source-generated, so it is trimming- and NativeAOT-safe. Safe to call repeatedly.
    /// </summary>
    /// <remarks>
    /// <c>AddElarionCalDav</c> and <c>AddElarionCardDav</c> call this method themselves. The store of the published
    /// collections comes with the first source that publishes (<c>AddElarionCalDavSource</c>, <c>AddElarionCardDavSource</c>).
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The options from code. The section of the host's configuration wins over them.</param>
    /// <example>
    /// <code>
    /// // appsettings.json: { "WebDav": { "Prefix": "/dav", "JournalRetention": "60.00:00:00" } }
    /// builder.Services.AddElarionWebDav(options => options.MaxJournalRowsPerCollection = 5_000);
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionWebDav(this IServiceCollection services, Action<WebDavOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        SectionOptions.Add<WebDavOptions>(services, WebDavOptions.SectionName, static (options, section) => section.Bind(options), configure);
        services.AddOptions<WebDavOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WebDavOptions>, WebDavOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<DavDispatcher>();
        return services;
    }

    /// <summary>
    /// Registers the <see cref="InMemoryDavCollectionStore"/>, replacing any other store and its tables: tests and
    /// single-node development only, because the published collections vanish on restart and no transaction is joined.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddElarionInMemoryDavStore(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        PublishedCollections.RemoveStore(services);
        services.AddSingleton<IDavCollectionStore, InMemoryDavCollectionStore>();
        return services;
    }
}
