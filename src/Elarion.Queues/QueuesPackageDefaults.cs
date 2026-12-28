using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Queues.QueuesPackageDefaults")]

namespace Elarion.Queues;

/// <summary>
/// The default registration of <c>Elarion.Queues</c> (ADR-0152): the queues and their worker on the host's SQL session, when
/// the host names a SQL database, with the options of <c>Elarion:Queues</c>. A host without one registers nothing, and a
/// composed handler of a queue then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class QueuesPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered the queues itself, with its own options, keeps them. A package that added them has none.
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IConfigureOptions<QueuesOptions>)))
            elarion.Services.AddElarionQueues(elarion.Configuration);
    }
}
