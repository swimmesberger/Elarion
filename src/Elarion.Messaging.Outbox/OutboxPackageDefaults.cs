using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Messaging.Outbox.OutboxPackageDefaults")]

namespace Elarion.Messaging.Outbox;

/// <summary>
/// The default registration of <c>Elarion.Messaging.Outbox</c> (ADR-0152): the transactional outbox on the host's SQL
/// session, registered when the host names a SQL database. Its options stay the host's:
/// <c>builder.Services.Configure&lt;OutboxOptions&gt;(…)</c>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class OutboxPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered the outbox itself, with its own options, keeps them.
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IOutboxStore)))
            elarion.Services.AddElarionOutbox();
    }
}
