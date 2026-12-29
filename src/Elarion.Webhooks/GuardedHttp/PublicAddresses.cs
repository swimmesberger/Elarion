using System.Net;
using System.Net.Sockets;

namespace Elarion.Webhooks.GuardedHttp;

/// <summary>
/// Tells a public address from one that means a place inside a network (spec 0159, FR-027). The table follows the registries of special
/// addresses of IANA.
/// </summary>
internal static class PublicAddresses {
    private static readonly IPNetwork[] RefusedIPv4 = [
        IPNetwork.Parse("0.0.0.0/8"), // this host
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"), // shared by the customers of a provider
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("168.63.129.16/32"), // public by its number, and the platform of Azure from inside a machine there
        IPNetwork.Parse("169.254.0.0/16"), // link-local, with the metadata service of most clouds
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4")
    ];

    // Everything else in IPv6 is refused, so an address space that gets a meaning later is refused until somebody looks at it.
    private static readonly IPNetwork PublicIPv6 = IPNetwork.Parse("2000::/3");

    private static readonly IPNetwork[] RefusedIPv6 = [
        IPNetwork.Parse("2001::/23"), // protocols, with Teredo, which has an IPv4 address inside
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"), // 6to4, which has an IPv4 address inside
        IPNetwork.Parse("3fff::/20")
    ];

    /// <summary>The address in the form the tables know: an IPv4 address that is written as IPv6 is that IPv4 address.</summary>
    public static IPAddress Normalize(IPAddress address) {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public static bool Contains(IPAddress address) {
        var plain = Normalize(address);
        return plain.AddressFamily switch {
            AddressFamily.InterNetwork => !IsIn(RefusedIPv4, plain),
            AddressFamily.InterNetworkV6 => PublicIPv6.Contains(plain) && !IsIn(RefusedIPv6, plain),
            _ => false
        };
    }

    private static bool IsIn(IPNetwork[] networks, IPAddress address) {
        foreach (var network in networks)
            if (network.Contains(address)) return true;
        return false;
    }
}
