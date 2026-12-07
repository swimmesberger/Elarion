using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.JsonRpc;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.AspNetCore.AspNetCorePackageDefaults")]

namespace Elarion.AspNetCore;

/// <summary>
/// The default registration of <c>Elarion.AspNetCore</c> (ADR-0152): ASP.NET's JSON options aligned with Elarion's,
/// the JSON-RPC endpoint when a composed module has an operation on it, and the start check that refuses a web host
/// that never mapped its routes with <c>app.MapElarion()</c>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class AspNetCorePackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        services.AddElarionHttpJson();
        if (elarion.Uses(ElarionCapability.JsonRpc)) {
            services.AddElarionJsonRpcDispatcher();
            services.AddElarionJsonRpc();
        }

        // Only a host that serves HTTP must map its routes; a worker that references the package for its types need not.
        elarion.CheckAtStart(static provider =>
            provider.GetService<IServer>() is not null && provider.GetService<ElarionEndpointMap>() is { IsMapped: false }
                ? "The host serves HTTP, and maps none of its operations: call app.MapElarion() after app.UseElarion()."
                : null);
    }
}
