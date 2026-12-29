using System.Net;

namespace Elarion.Webhooks.GuardedHttp;

/// <summary>What a host allows beyond public addresses on port 443.</summary>
internal sealed record GuardedHttpRules {
    public const int MaxUrlLength = 2048;

    /// <summary>Networks whose addresses are called although they are not public.</summary>
    public IReadOnlyList<IPNetwork> AllowedNetworks { get; init; } = [];

    public IReadOnlyList<int> AllowedPorts { get; init; } = [443];

    /// <summary><c>http</c> as well as <c>https</c>; for a developer's machine.</summary>
    public bool AllowHttp { get; init; }

    /// <summary>The proxy that makes the connections. It resolves the names, so it decides which addresses are called.</summary>
    public Uri? Proxy { get; init; }

    /// <summary>Reads a URL somebody entered. The rules of its form need no network; the address is checked by <see cref="GuardedConnector"/>.</summary>
    /// <param name="text">The URL.</param>
    /// <param name="url">The URL in the form it is called in.</param>
    /// <returns>What is wrong with it, for the person who entered it, or <see langword="null"/>.</returns>
    public string? Read(string text, out Uri? url) {
        url = null;
        if (text.Length > MaxUrlLength) return $"The URL is longer than {MaxUrlLength} characters.";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var read)) return "This is no absolute URL.";
        if (Check(read) is { } problem) return problem;
        url = read;
        return null;
    }

    /// <summary>What is wrong with the form of the URL, or <see langword="null"/>.</summary>
    public string? Check(Uri url) {
        var isHttp = url.Scheme == Uri.UriSchemeHttp;
        if (url.Scheme != Uri.UriSchemeHttps && !(AllowHttp && isHttp)) return "The URL has to begin with https://.";
        if (url.UserInfo.Length > 0) return "The URL must not have a user or a password.";
        if (url.Fragment.Length > 0) return "The URL must not have a fragment (#…).";
        if (!IsName(url)) return "The URL has to name its server by a name, not by an address.";
        return AllowedPorts.Contains(url.Port) || (isHttp && url.IsDefaultPort)
            ? null
            : $"The port {url.Port} is not allowed; allowed is {string.Join(", ", AllowedPorts)}.";
    }

    public bool Allows(IPAddress address) {
        if (PublicAddresses.Contains(address)) return true;
        var plain = PublicAddresses.Normalize(address);
        foreach (var network in AllowedNetworks)
            if (network.Contains(plain)) return true;
        return false;
    }

    private static bool IsName(Uri url) {
        if (url.HostNameType != UriHostNameType.Dns) return false;
        string host;
        try {
            // The form the call uses: other digits than ASCII ones are plain digits only here.
            host = url.IdnHost;
        }
        catch (UriFormatException) {
            return false;
        }

        host = host.TrimEnd('.');
        // No top-level domain is a number, and what ends in one is read as an address by some resolvers: 127.1, 0x7f.1, 2130706433.
        var last = host[(host.LastIndexOf('.') + 1)..];
        return last.Length > 0 && !IPAddress.TryParse(host, out _) && !IsNumber(last);
    }

    private static bool IsNumber(string label) {
        return label.All(char.IsAsciiDigit)
               || (label.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && label.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0);
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
}
