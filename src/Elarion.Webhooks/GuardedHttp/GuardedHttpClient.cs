using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Elarion.Webhooks.GuardedHttp;

/// <summary>Why a call got no answer (spec 0159, FR-030).</summary>
internal enum GuardedCallProblem {
    /// <summary>The name has no address, or one that must not be called.</summary>
    Address,

    /// <summary>There was no connection, or it ended before an answer.</summary>
    Connection,

    /// <summary>There was no trusted certificate for the name.</summary>
    Certificate,

    /// <summary>The time was over.</summary>
    Time
}

/// <summary>What is kept of a call: never a body or a header of the answer.</summary>
internal sealed record GuardedAnswer {
    /// <summary>The status, or <see langword="null"/> when there was no answer.</summary>
    public int? Status { get; init; }

    /// <summary>Whether the server took it.</summary>
    public bool IsTaken => Status is >= 200 and < 300;

    public GuardedCallProblem? Problem { get; init; }

    /// <summary>How long the server asks to be left alone.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>How long the call took, for the host. A user gets <see cref="TookForUser"/>.</summary>
    public required TimeSpan Took { get; init; }

    /// <summary>
    /// How long the server took, or <see langword="null"/> when its address was refused: a name of the inner network is answered faster than
    /// one that does not exist, which would tell them apart.
    /// </summary>
    public TimeSpan? TookForUser => Problem == GuardedCallProblem.Address ? null : Took;

    /// <summary>What happened, for the log of the operator and for nobody else: it may name an address of the inner network.</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// Posts to a URL somebody else entered, without being a way into the network of the host (ADR-0312, points 11 to 13). It knows nothing of
/// webhooks.
/// </summary>
internal sealed class GuardedHttpClient(GuardedHttpRules rules, HttpMessageHandler handler, TimeProvider clock) : IDisposable {
    /// <summary>The time for a whole call, until the headers of the answer are there.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly MediaTypeHeaderValue Json = new("application/json");

    private readonly HttpMessageInvoker _invoker = new(handler);

    /// <summary>A handler that connects only where <paramref name="connector"/> allows it, or through the proxy the host names.</summary>
    public static SocketsHttpHandler CreateHandler(GuardedHttpRules rules, GuardedConnector connector) {
        var handler = new SocketsHttpHandler {
            // A redirect is an address nobody checked, and the environment's proxy is one nobody named.
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            // The trace of the application is nobody else's.
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            // A connection that is used again was not checked again, so it must not get old: a minute since the check, and the lifetime counts
            // from the end of the handshake.
            PooledConnectionLifetime = TimeSpan.FromSeconds(55),
            MaxResponseHeadersLength = 16,
            // Nobody reads the body of an answer. A connection that has one is closed.
            MaxResponseDrainSize = 0,
            // A certificate names URLs of its issuer and of its revocation, and whoever made it chose them. Building the chain would call them
            // past the connect callback and past the proxy: any http address of the inner network, before the certificate is trusted.
            SslOptions = {
                CertificateChainPolicy = new X509ChainPolicy {
                    DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
                }
            }
        };
        if (rules.Proxy is { } proxy) {
            handler.UseProxy = true;
            // The address without the password, since .NET names it in its messages.
            handler.Proxy = new WebProxy(new UriBuilder(proxy) { UserName = "", Password = "" }.Uri) { Credentials = CredentialsOf(proxy) };
        }
        else {
            handler.ConnectCallback = connector.ConnectAsync;
        }

        return handler;
    }

    /// <summary>Posts the JSON to the URL and answers what became of it. Only <paramref name="ct"/> throws.</summary>
    public async Task<GuardedAnswer> PostAsync(Uri url, ReadOnlyMemory<byte> json, IEnumerable<KeyValuePair<string, string>> headers,
        CancellationToken ct) {
        var began = clock.GetTimestamp();
        // The URL was checked when it was entered, by the rules of that day.
        if (rules.Check(url) is { } refused)
            return new GuardedAnswer { Problem = GuardedCallProblem.Address, Took = TimeSpan.Zero, Detail = refused };

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        // Exactly this version: a connection of HTTP/3 does not go through the connect callback, which checks the address.
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        request.Content = new ReadOnlyMemoryContent(json) { Headers = { ContentType = Json } };
        // Common firewalls refuse a request without one. It is the same for every application and names none.
        request.Headers.TryAddWithoutValidation("User-Agent", "Webhooks/1.0");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);

        using var time = new CancellationTokenSource(Timeout, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(time.Token, ct);
        try {
            // An invoker returns when the headers are there, and disposing the answer lets go of the rest.
            using var response = await _invoker.SendAsync(request, either.Token).ConfigureAwait(false);
            return new GuardedAnswer {
                Status = (int)response.StatusCode, RetryAfter = RetryAfterOf(response), Took = clock.GetElapsedTime(began)
            };
        }
        catch (Exception problem) {
            // Whatever ended the call while its caller gave up, the caller gets the cancellation and not a message about an inner address.
            ct.ThrowIfCancellationRequested();
            return new GuardedAnswer { Problem = Classify(problem), Took = clock.GetElapsedTime(began), Detail = DetailOf(problem) };
        }
    }

    public void Dispose() {
        _invoker.Dispose();
    }

    private static GuardedCallProblem Classify(Exception problem) {
        for (var at = problem; at is not null; at = at.InnerException)
            switch (at) {
                case AddressRefusedException: return GuardedCallProblem.Address;
                case AuthenticationException: return GuardedCallProblem.Certificate;
                case TimeoutException or OperationCanceledException: return GuardedCallProblem.Time;
            }

        return GuardedCallProblem.Connection;
    }

    // Only messages that are known to have no text of the server in them. The others quote it: a status line or a header it made up.
    private static string DetailOf(Exception problem) {
        var error = HttpRequestError.Unknown;
        for (var at = problem; at is not null; at = at.InnerException)
            switch (at) {
                case AddressRefusedException or AuthenticationException or SocketException or TimeoutException: return at.Message;
                case HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } request: error = request.HttpRequestError; break;
            }

        return $"{problem.GetType().Name} ({error})";
    }

    private TimeSpan? RetryAfterOf(HttpResponseMessage response) {
        var value = response.Headers.RetryAfter;
        var wait = value?.Delta ?? value?.Date - clock.GetUtcNow();
        return wait > TimeSpan.Zero ? wait : null;
    }

    private static NetworkCredential? CredentialsOf(Uri proxy) {
        if (proxy.UserInfo.Length == 0) return null;
        var parts = proxy.UserInfo.Split(':', 2);
        return new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
    }
}
