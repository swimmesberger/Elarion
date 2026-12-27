using System.Net;
using Elarion.Abstractions.Dispatch;
using Grpc.Core;

namespace Elarion.Grpc;

/// <summary>Reads the address out of <see cref="ServerCallContext.Peer"/>, the only place gRPC gives it.</summary>
internal static class GrpcPeer {
    // "ipv4:192.0.2.1:50051", "ipv6:[2001:db8::1]:50051" (the brackets may be percent-encoded), "unix:/path".
    public static CallerAddress AddressOf(ServerCallContext call) {
        var peer = call.Peer;
        if (peer is null || !peer.StartsWith("ipv", StringComparison.Ordinal)) return new CallerAddress((IPAddress?)null);

        var endpoint = Uri.UnescapeDataString(peer[(peer.IndexOf(':') + 1)..]);
        return new CallerAddress(IPEndPoint.TryParse(endpoint, out var parsed) ? parsed.Address : null);
    }
}
