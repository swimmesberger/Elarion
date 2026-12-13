using System.Reflection;
using Elarion.Abstractions.Hosting;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey,
    "global::Elarion.EntityFrameworkCore.UnitOfWork.EntityFrameworkUnitOfWorkPackageDefaults")]

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>The default of <c>Elarion.EntityFrameworkCore.UnitOfWork</c> (ADR-0152).</summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class EntityFrameworkUnitOfWorkPackageDefaults : IElarionPackageDefaults {
    /// <summary>
    /// Adds the start check that refuses a host that composes a context taking the host's EF Core provider
    /// (<c>AddElarionDbContext&lt;T&gt;()</c>) and names none with <c>UseDbContextProvider</c>.
    /// </summary>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.CheckAtStart(HostDbContextProvider.Missing);
    }
}
