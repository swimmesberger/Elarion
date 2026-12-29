using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Elarion.Tests.Webhooks;

/// <summary>
/// A server on the loopback that gives every request the same answer and keeps what came: a socket, so a test sees each header, the name in
/// the handshake, and how often somebody connected.
/// </summary>
internal sealed class TlsServer : IAsyncDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _end = new();
    private readonly Func<Stream, CancellationToken, Task> _answer;
    private readonly bool _isTls;
    private readonly SslStreamCertificateContext _context;
    private readonly Task _loop;

    /// <param name="certificateName">The name in the certificate.</param>
    /// <param name="answer">Answers a request.</param>
    /// <param name="isTls">Whether it speaks TLS.</param>
    /// <param name="issuerUrl">The URL the certificate names for its issuer and its revocation.</param>
    public TlsServer(string certificateName, Func<Stream, CancellationToken, Task> answer, bool isTls = true, string? issuerUrl = null) {
        Certificate = CreateCertificate(certificateName, issuerUrl);
        // Offline: a server fetches the issuer of its own certificate as well, and a test must not take that for a call of the client.
        _context = SslStreamCertificateContext.Create(Certificate, null, offline: true);
        _answer = answer;
        _isTls = isTls;
        _listener.Start();
        _loop = AcceptAsync();
    }

    public TlsServer(string certificateName, string answer, bool isTls = true, string? issuerUrl = null)
        : this(certificateName, async (stream, ct) => await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), ct), isTls, issuerUrl) { }

    public X509Certificate2 Certificate { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections { get; private set; }

    /// <summary>The name the caller asked for in the handshake.</summary>
    public string? AskedName { get; private set; }

    /// <summary>What the handshake agreed on, of HTTP/2 first and HTTP/1.1 second.</summary>
    public SslApplicationProtocol Protocol { get; private set; }

    /// <summary>The requests as they came, with their bodies.</summary>
    public List<string> Requests { get; } = [];

    public TaskCompletionSource GotRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync() {
        await _end.CancelAsync();
        _listener.Stop();
        await _loop;
        Certificate.Dispose();
        _end.Dispose();
    }

    private async Task AcceptAsync() {
        var open = new List<Task>();
        while (!_end.IsCancellationRequested)
            try {
                var client = await _listener.AcceptTcpClientAsync(_end.Token);
                Connections++;
                open.Add(ServeAsync(client));
            }
            catch (Exception) when (_end.IsCancellationRequested) {
                break;
            }

        await Task.WhenAll(open);
    }

    private async Task ServeAsync(TcpClient client) {
        using var _ = client;
        try {
            Stream stream = client.GetStream();
            if (_isTls) {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync((_, hello, _, _) => {
                    AskedName = hello.ServerName;
                    return ValueTask.FromResult(new SslServerAuthenticationOptions {
                        ServerCertificateContext = _context, ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]
                    });
                }, null, _end.Token);
                Protocol = tls.NegotiatedApplicationProtocol;
                stream = tls;
            }

            await using (stream)
                while (await ReadAsync(stream) is { } request) {
                    Requests.Add(request);
                    GotRequest.TrySetResult();
                    await _answer(stream, _end.Token);
                }
        }
        catch (Exception problem) when (problem is IOException or OperationCanceledException or ObjectDisposedException
                                             or System.Security.Authentication.AuthenticationException) {
            // The caller went away, the answer was to hang up, or the test is over.
        }
    }

    private async Task<string?> ReadAsync(Stream stream) {
        var text = new StringBuilder();
        var buffer = new byte[8192];
        while (true) {
            var read = await stream.ReadAsync(buffer, _end.Token);
            if (read == 0) return null;
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            var request = text.ToString();
            var head = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (head < 0) continue;
            var length = request[..head].Split("\r\n").FirstOrDefault(static line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var expected = length is null ? 0 : int.Parse(length.Split(':')[1]);
            if (Encoding.UTF8.GetByteCount(request[(head + 4)..]) >= expected) return request;
        }
    }

    private static X509Certificate2 CreateCertificate(string name, string? issuerUrl) {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        if (issuerUrl is not null) {
            request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension([issuerUrl + "ocsp"], [issuerUrl + "issuer"]));
            request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([issuerUrl + "crl"]));
        }

        using var ephemeral = issuerUrl is null
            ? request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1))
            : Issue(request, key);
        // Schannel takes no key that exists in memory only.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    // By somebody nobody knows: only a certificate with an issuer of its own makes a caller look for that one.
    private static X509Certificate2 Issue(CertificateRequest request, ECDsa key) {
        using var issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var issued = request.Create(new X500DistinguishedName("CN=Nobody"), X509SignatureGenerator.CreateForECDsa(issuer),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), [1, 2, 3]);
        return issued.CopyWithPrivateKey(key);
    }
}
