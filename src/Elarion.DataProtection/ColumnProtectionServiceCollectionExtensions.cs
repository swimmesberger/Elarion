using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Data Protection as the protector of protected columns.</summary>
public static class ColumnProtectionServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="DataProtectionColumnProtector"/> as the <see cref="IColumnProtector"/> (an earlier
    /// registration of another protector wins) and makes sure ASP.NET Core Data Protection is registered. A host that
    /// composes with <c>AddElarion</c> needs no call: referencing <c>Elarion.DataProtection</c> registers it as soon as a
    /// composed module uses protected columns, and checks the key ring at start.
    /// </summary>
    /// <remarks>
    /// This calls <c>AddDataProtection()</c>, which keeps what the application configured. Configure key persistence
    /// and sharing yourself (<c>AddDataProtection().PersistKeysToDbContext&lt;T&gt;()</c> or another
    /// <c>PersistKeysTo…</c>): outside Development the host refuses to start without it, because the fallback key ring
    /// is local to the machine, or in memory in a container, and protected columns are lost with it. A key ring kept
    /// anywhere but the file system must also be encrypted at rest (<c>ProtectKeysWithCertificate</c> or another
    /// <c>ProtectKeysWith…</c>), or the host refuses to start: keys that rest in the database in the clear are read by
    /// whoever reads the protected columns.
    /// </remarks>
    public static IServiceCollection AddElarionColumnProtection(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddDataProtection();
        services.TryAddSingleton<IColumnProtector, DataProtectionColumnProtector>();
        return services;
    }
}
