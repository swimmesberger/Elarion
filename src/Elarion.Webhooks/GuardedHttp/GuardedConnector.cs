using System.Net;
using System.Net.Sockets;

namespace Elarion.Webhooks.GuardedHttp;

/// <summary>Answers the addresses of a name.</summary>
internal interface INameResolver {
    Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct);
}

internal sealed class SystemNameResolver : INameResolver {
    public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) {
        // The lookup itself does not end with the token once it runs, only the wait for it.
        return Dns.GetHostAddressesAsync(name, ct).WaitAsync(ct);
    }
}

/// <summary>
/// The name has no address, or one that must not be called. The message is for the log of the operator; a user must not learn which of the
/// two it was (spec 0159, FR-031).
/// </summary>
internal sealed class AddressRefusedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Opens connections to addresses it has checked, and to no others (ADR-0312, point 11). The name is resolved once: what was checked is what
/// is connected to, so a name that answers another address a moment later changes nothing.
/// </summary>
internal sealed class GuardedConnector(GuardedHttpRules rules, INameResolver resolver) {
    // Shorter than the time the handler gives a connection, so an address that does not answer leaves some for the next one.
    private static readonly TimeSpan TimeForAllAddresses = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How many addresses of a name are tried. All of them are checked; trying them all would let one name make a call to a thousand addresses.
    /// </summary>
    internal const int MaxDialled = 4;

    /// <summary>Opens a connection to one address; a test looks at which one it would be.</summary>
    internal Func<IPEndPoint, CancellationToken, ValueTask<Stream>> Dial { get; init; } = DialAsync;

    /// <summary>The addresses of the name.</summary>
    /// <exception cref="AddressRefusedException">There is none, or one of them must not be called.</exception>
    public async Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) {
        IPAddress[] addresses;
        try {
            addresses = await resolver.ResolveAsync(name, ct).ConfigureAwait(false);
        }
        catch (SocketException problem) {
            throw new AddressRefusedException($"The name was not resolved ({problem.SocketErrorCode}).", problem);
        }
        catch (ArgumentException problem) {
            throw new AddressRefusedException("The name is longer than a name can be.", problem);
        }

        if (addresses.Length == 0) throw new AddressRefusedException("The name has no address.");
        // One refused address refuses the name: whoever answers it could mix one in and wait until the others do not answer.
        foreach (var address in addresses)
            if (!rules.Allows(address)) throw new AddressRefusedException($"The name has the address {address}, which is not public and in no allowed network.");
        return addresses;
    }

    /// <summary>The <see cref="SocketsHttpHandler.ConnectCallback"/>.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct) {
        var target = context.DnsEndPoint;
        var addresses = await ResolveAsync(target.Host, ct).ConfigureAwait(false);
        var share = TimeForAllAddresses / Math.Min(addresses.Length, MaxDialled);
        Exception? last = null;
        foreach (var address in addresses.Take(MaxDialled)) {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
            time.CancelAfter(share);
            try {
                // An IPv4 address that is written as IPv6 cannot be called in that form.
                return await Dial(new IPEndPoint(PublicAddresses.Normalize(address), target.Port), time.Token).ConfigureAwait(false);
            }
            catch (SocketException problem) {
                last = problem;
            }
            catch (OperationCanceledException problem) when (!ct.IsCancellationRequested) {
                last = new TimeoutException("The address did not answer.", problem);
            }
        }

        throw last!;
    }

    private static async ValueTask<Stream> DialAsync(IPEndPoint address, CancellationToken ct) {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try {
            await socket.ConnectAsync(address, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch {
            socket.Dispose();
            throw;
        }
    }
}
