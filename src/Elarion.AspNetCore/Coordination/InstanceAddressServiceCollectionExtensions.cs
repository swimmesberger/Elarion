using System.Net.NetworkInformation;
using System.Net.Sockets;
using Elarion.Abstractions.Coordination;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers this instance's advertised address (ADR-0050): what a role lease publishes on its row so
/// non-holders can reach the holder (e.g. through <c>UseElarionRoleHolderProxy</c>).
/// </summary>
public static class InstanceAddressServiceCollectionExtensions {
    /// <summary>
    /// Registers the <see cref="IInstanceAddressProvider"/>. With <paramref name="advertisedAddress"/>
    /// set, that exact base address is advertised (use behind NAT/proxies or for HTTPS between
    /// instances); otherwise the address is auto-detected from the server's bound endpoints, with
    /// wildcard hosts (<c>0.0.0.0</c>, <c>[::]</c>, <c>+</c>, <c>*</c>) replaced by the machine's
    /// first non-loopback IPv4 address — the flat-network happy path.
    /// </summary>
    public static IServiceCollection AddElarionInstanceAddress(
        this IServiceCollection services,
        string? advertisedAddress = null) {
        ArgumentNullException.ThrowIfNull(services);
        if (advertisedAddress is not null)
            services.TryAddSingleton<IInstanceAddressProvider>(
                new FixedInstanceAddressProvider(advertisedAddress.TrimEnd('/')));
        else
            services.TryAddSingleton<IInstanceAddressProvider, ServerAddressInstanceAddressProvider>();

        return services;
    }

    private sealed class FixedInstanceAddressProvider(string address) : IInstanceAddressProvider {
        public string? GetInstanceAddress() {
            return address;
        }
    }
}
