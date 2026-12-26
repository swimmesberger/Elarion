using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Serialization;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Session;

/// <summary>
/// Wires the framework-shipped client-capability bootstrap (<see cref="SessionHandler"/>) — the DI registration and
/// the named-bus exposure. REST exposure is a separate concrete <c>MapElarionSession</c> in <c>Elarion.AspNetCore</c>
/// (ASP.NET's source generator needs a concrete call — see <c>ADR-0031</c>). The capability composes existing seams
/// only, so a host opts in and chooses which surfaces it wants.
/// </summary>
public static class ElarionSessionServiceCollectionExtensions {
    /// <summary>The operation name the session bootstrap is exposed under on the named bus (JSON-RPC / MCP).</summary>
    public const string OperationName = "elarion.session";

    /// <summary>
    /// Registers the session bootstrap handler and the deployment <paramref name="manifest"/>. The composition entry
    /// calls it with the manifest the generated bootstrapper builds (ADR-0152). Idempotent; the handler's
    /// flag/variant and authorization-options dependencies are all optional, so this works whether or not the host
    /// uses feature flags or authorization.
    /// </summary>
    /// <remarks>
    /// Also contributes the framework-owned <see cref="SessionJsonContext"/> to the canonical
    /// <c>IElarionJsonSerialization</c> (ADR-0023), so the session's wire types serialize AOT-safely on every
    /// transport with no host wiring — the same self-registration every other subsystem's <c>Add…</c> performs.
    /// </remarks>
    public static IServiceCollection AddElarionSession(
        this IServiceCollection services, ClientCapabilityManifest manifest) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(manifest);

        services.TryAddSingleton(manifest);
        services.TryAddScoped<IHandler<SessionRequest, Result<SessionResponse>>, SessionHandler>();
        // The way in the session's routes resolve (ADR-0246). It admits every caller, as the way in of an [AllowAnonymous]
        // operation does (spec 0088, FR-009), so no stage stands before the handler: no global rule, no permission
        // ceiling. The handler answers each caller its own snapshot, an anonymous caller and one a global rule would
        // refuse included, and a frontend must be able to read it to learn what it may show.
        services.TryAddScoped<IOperation<SessionRequest, Result<SessionResponse>>>(static sp =>
            new Operation<SessionRequest, Result<SessionResponse>>(
                sp.GetRequiredService<IHandler<SessionRequest, Result<SessionResponse>>>()));

        // The session's wire types are framework-owned, so this capability contributes its own source-generated JSON
        // context — the host never wires serialization for a framework feature (ADR-0023). Registered via
        // ConfigureElarionJson (which self-registers the accessor); a duplicate host contribution is harmless
        // (first-match-wins over identical type infos).
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(SessionJsonContext.Default));
        return services;
    }

    /// <summary>
    /// Registers an <see cref="IClientSnapshotContributor{TSection}"/> that adds one named section to the snapshot, and
    /// (when <paramref name="sectionResolver"/> is supplied) contributes the resolver its payload types are
    /// declared in to the canonical <c>IElarionJsonSerialization</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="sectionResolver">
    /// The source-generated <c>JsonSerializerContext</c> (or any <see cref="IJsonTypeInfoResolver"/>) declaring the
    /// contributor's payload types. Section payloads are serialized from their runtime type, so a payload type
    /// absent from every registered resolver throws at serialization time under AOT rules; pass the contributor's
    /// own context here and the snapshot stays reflection-free. Omit it only when the payload types are already
    /// contributed elsewhere.
    /// </param>
    /// <remarks>
    /// Additive and per-contributor: call it once per section. Contributors are scoped, so they may inject the
    /// current user, a <c>DbContext</c>, or any other request-scoped service. Registering the same contributor
    /// type twice is a no-op; a second contributor for a section name throws an <see cref="InvalidOperationException"/>.
    /// The section's name and payload type are registered as a <see cref="ClientSnapshotSection"/>, which the schema
    /// export lists.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionSession(builder.Configuration.GetClientCapabilityManifest());
    /// builder.Services.AddElarionClientSnapshotContributor&lt;TenantSectionContributor, TenantSection&gt;(
    ///     TenantSectionJsonContext.Default);
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionClientSnapshotContributor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContributor, TSection>(
        this IServiceCollection services,
        IJsonTypeInfoResolver? sectionResolver = null)
        where TContributor : class, IClientSnapshotContributor<TSection>
        where TSection : class {
        ArgumentNullException.ThrowIfNull(services);

        var section = new ClientSnapshotSection(TContributor.SectionName, typeof(TSection), typeof(TContributor));
        var declared = services
            .Where(static d => !d.IsKeyedService && d.ServiceType == typeof(ClientSnapshotSection))
            .Select(static d => d.ImplementationInstance as ClientSnapshotSection)
            .FirstOrDefault(other => string.Equals(other?.Name, section.Name, StringComparison.Ordinal));
        if (declared is not null && declared != section)
            throw new InvalidOperationException(
                $"The client snapshot section '{section.Name}' has two contributors, '{declared.ContributorType}' and "
                + $"'{section.ContributorType}'. A frontend reads a section by its name, so each needs a name of its own.");

        if (declared is null) {
            services.AddSingleton(section);
            services.TryAddScoped<TContributor>();
            services.AddScoped(static sp => new ClientSnapshotSectionReader(
                TContributor.SectionName,
                async ct => await sp.GetRequiredService<TContributor>().GetSectionAsync(ct).ConfigureAwait(false)));
        }

        if (sectionResolver is not null) services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(sectionResolver));
        return services;
    }

    /// <summary>
    /// Maps the session bootstrap onto the named bus under <see cref="OperationName"/> for the given
    /// <paramref name="transports"/> (JSON-RPC and MCP by default). The composition entry maps it onto the dispatcher it
    /// builds (ADR-0031, ADR-0152).
    /// </summary>
    public static OperationDispatcher MapElarionSession(
        this OperationDispatcher dispatcher,
        OperationTransports transports = OperationTransports.All) {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return dispatcher.Map<SessionRequest, SessionResponse>(OperationName, transports);
    }
}
