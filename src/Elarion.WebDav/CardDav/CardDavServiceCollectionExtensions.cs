using System.Diagnostics.CodeAnalysis;
using Elarion.CardDav;
using Elarion.Contacts;
using Elarion.ConfigurationSections;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers CardDAV (ADR-0113).</summary>
public static class CardDavServiceCollectionExtensions {
    /// <summary>
    /// Registers CardDAV on the WebDAV core (<see cref="WebDavServiceCollectionExtensions.AddElarionWebDav"/>): the
    /// address-book protocol, <see cref="ICardDavPublisher"/> (scoped) and <see cref="ContactReader"/>, with
    /// <see cref="CardDavOptions"/>, which it reads from the <see cref="CardDavOptions.SectionName"/> section of the host's
    /// configuration. Binding is source-generated, so it is trimming- and NativeAOT-safe. Safe to call repeatedly. The address
    /// books, and the store of what is published to them, come with <see cref="AddElarionCardDavSource{TQuery}"/>; live ones
    /// need no store. The host's <c>MapElarionDav()</c> serves them beside any calendars.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The options from code. The section of the host's configuration wins over them.</param>
    /// <example>
    /// <code>
    /// // appsettings.json: { "CardDav": { "ContactRead": { "MaxContacts": 5000 } } }
    /// builder.Services.AddElarionCardDav();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionCardDav(this IServiceCollection services, Action<CardDavOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionWebDav();
        services.AddElarionContacts();
        SectionOptions.Add<CardDavOptions>(services, CardDavOptions.SectionName,
            static (options, section) => section.GetSection(nameof(CardDavOptions.ContactRead)).Bind(options.ContactRead), configure);
        services.AddOptions<CardDavOptions>().ValidateOnStart();
        DavSources.AddRegistry<CardDavSourceListing, CardDavOptions>(services, CardDavSourceKind.Value);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDavProtocol, CardDavProtocol>());
        services.TryAddScoped<ICardDavPublisher, CardDavPublisher>();
        return services;
    }

    /// <summary>
    /// Registers the address-book source <typeparamref name="TQuery"/> (spec 0007 FR-011): every DAV request invokes its
    /// handler through the handler pipeline as the authenticated user and serves only the address books it returns. Call
    /// it in the module's <c>ConfigureServices</c>, so a disabled module registers no source. It brings the PostgreSQL store of
    /// the published address books and its migration stream, unless an <see cref="IDavCollectionStore"/> is registered.
    /// </summary>
    /// <typeparam name="TQuery">The source's query request.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <exception cref="InvalidOperationException">The source name is invalid, or another address-book source has the same name (FR-014).</exception>
    /// <remarks>
    /// The host refuses to start when no <c>IHandler&lt;TQuery, Result&lt;CardDavSourceListing&gt;&gt;</c> is registered
    /// for the source, so a missing handler is not first noticed by a contacts app.
    /// </remarks>
    public static IServiceCollection AddElarionCardDavSource<TQuery>(this IServiceCollection services) where TQuery : ICardDavSource<TQuery>, new() {
        ArgumentNullException.ThrowIfNull(services);
        DavSources.Register<TQuery, CardDavSourceListing, CardDavOptions>(services, TQuery.SourceName, CardDavSourceKind.Value);
        PublishedCollections.AddDefaultStore(services);
        return services;
    }

    /// <summary>
    /// Registers the live address-book source <typeparamref name="TQuery"/> (ADR-0113, amendment 2026-11-27): its handler
    /// decides which address books the current user sees, as for <see cref="AddElarionCardDavSource{TQuery}"/>, and
    /// <typeparamref name="TAddressBooks"/> (scoped) reads their contacts per request as that user, so a contact's
    /// visibility follows the application's rules without publishing one address book per viewer. Its address books have
    /// a CTag and no sync token; nothing is published into them.
    /// </summary>
    /// <typeparam name="TQuery">The source's query request.</typeparam>
    /// <typeparam name="TAddressBooks">Reads the contacts of the source's address books.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <exception cref="InvalidOperationException">The source name is invalid, or another address-book source has the same name.</exception>
    /// <example>
    /// <code>
    /// services.AddElarionCardDavLiveSource&lt;MyContacts, VisibleContacts&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionCardDavLiveSource<TQuery,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAddressBooks>(this IServiceCollection services)
        where TQuery : ICardDavSource<TQuery>, new()
        where TAddressBooks : class, ICardDavLiveAddressBooks {
        ArgumentNullException.ThrowIfNull(services);
        DavSources.Register<TQuery, CardDavSourceListing, CardDavOptions>(services, TQuery.SourceName, CardDavSourceKind.Value);
        services.TryAddScoped<TAddressBooks>();
        services.AddSingleton(new CardDavLiveSourceRegistration(TQuery.SourceName, static provider => provider.GetRequiredService<TAddressBooks>()));
        return services;
    }
}
