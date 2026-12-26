using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Journals;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Journals.JournalsPackageDefaults")]

namespace Elarion.Journals;

/// <summary>
/// The default registration of <c>Elarion.Journals</c> (ADR-0152): the journals and their worker on the host's SQL session,
/// when the host names a SQL database, with the options of <c>Elarion:Journals</c>. A host without one registers nothing,
/// and a composed consumer of a journal then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class JournalsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered the journals itself, with its own options, keeps them.
        if (elarion.Database is { IsSql: true } && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IJournalStore)))
            elarion.Services.AddElarionJournals(elarion.Configuration);
    }
}
