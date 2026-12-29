using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Messaging;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Messaging.Journals.MessagingJournalsPackageDefaults")]

namespace Elarion.Messaging.Journals;

/// <summary>
/// The default registration of <c>Elarion.Messaging.Journals</c> (ADR-0152): the durable bus of integration events on the
/// host's SQL session, when the host names a SQL database and registered no other bus.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class MessagingJournalsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A bus the host registered itself stays.
        if ((elarion.Uses(ElarionCapability.EventConsumers) || elarion.Uses(ElarionCapability.IntegrationEvents))
            && elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IIntegrationEventBus)))
            elarion.Services.AddElarionDurableEvents();
    }
}
