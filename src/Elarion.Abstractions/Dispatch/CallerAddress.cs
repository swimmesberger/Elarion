using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// The network address a call came from. A transport that knows it puts it into the <see cref="DispatchScopeContext"/>
/// of the call; one that serves a <see cref="Connections.ClientConnection"/> gives the connection's
/// <see cref="Connections.ClientConnection.RemoteAddress"/> instead.
/// </summary>
/// <param name="Address">The address, or <see langword="null"/> when there is none (a Unix socket).</param>
public sealed record CallerAddress(IPAddress? Address) {
    /// <summary>
    /// What to count <paramref name="address"/> by: an IPv4 address itself, an IPv6 address by its first 64 bits, because
    /// whoever has one has the whole network behind it, and <c>none</c> without an address.
    /// </summary>
    public static string NetworkKey(IPAddress? address) {
        if (address is null) return "none";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt64BigEndian(bytes).ToString("x16", CultureInfo.InvariantCulture) + "/64";
    }
}
