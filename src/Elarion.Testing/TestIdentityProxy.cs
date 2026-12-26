using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Elarion.Testing;

/// <summary>
/// Stands in for the reverse proxy that signs people in, for a host with <c>AddElarionProxyIdentity</c>: it signs who somebody
/// is with a key of its own, publishes the key on a loopback port, and offers the settings that make the host trust it. It
/// passes no requests on; the test sends the signed identity itself.
/// </summary>
/// <example>
/// <code>
/// using var proxy = new TestIdentityProxy();
/// await using var host = ElarionHostProcess.Start(new ElarionHostProcessOptions {
///     Executable = "Orders.Api",
///     Settings = new Dictionary&lt;string, string?&gt;(proxy.Settings) { ["ConnectionStrings:Orders"] = connectionString }
/// });
/// proxy.SignIn(host.Client, new TestIdentity { Subject = "ada", Roles = ["admin"] });
/// </code>
/// </example>
public sealed class TestIdentityProxy : IDisposable {
    private const string Issuer = "https://proxy.test";
    private const string Audience = "elarion-test";
    private const string KeyId = "test";

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TcpListener _keys = new(IPAddress.Loopback, 0);
    private readonly byte[] _keySet;

    /// <summary>Makes a key and publishes it.</summary>
    public TestIdentityProxy() {
        _keySet = KeySet(_key);
        _keys.Start();
        Settings = new Dictionary<string, string?> {
            ["ProxyIdentity:Enabled"] = "true",
            ["ProxyIdentity:Issuer"] = Issuer,
            ["ProxyIdentity:JwksUrl"] = $"http://127.0.0.1:{((IPEndPoint)_keys.LocalEndpoint).Port}/",
            ["ProxyIdentity:RequireHttpsMetadata"] = "false",
            ["ProxyIdentity:Audiences:0"] = Audience,
            ["ProxyIdentity:TokenHeader"] = TokenHeader
        };
        _ = PublishAsync();
    }

    /// <summary>The request header the signed identity travels in.</summary>
    public string TokenHeader => "X-Test-Identity";

    /// <summary>
    /// The settings that make a host trust this proxy and no other, by their configuration key, in the section
    /// <c>ProxyIdentity</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Settings { get; }

    /// <summary>Signs <paramref name="identity"/>, as the proxy does for each request.</summary>
    /// <returns>The value of <see cref="TokenHeader"/>.</returns>
    public string Sign(TestIdentity identity) {
        ArgumentNullException.ThrowIfNull(identity);
        var now = DateTimeOffset.UtcNow;
        var expires = now + identity.ValidFor;
        var claims = new JsonObject {
            ["iss"] = Issuer,
            ["aud"] = identity.IsForAnotherApplication ? "another-application" : Audience,
            ["sub"] = identity.Subject,
            ["name"] = identity.Name ?? identity.Subject,
            ["email"] = identity.Email ?? $"{identity.Subject}@example.com",
            ["email_verified"] = true,
            ["roles"] = new JsonArray([.. identity.Roles.Select(static role => (JsonNode)role)]),
            // Before the end also for an identity that has expired: a token is never issued after its end.
            ["iat"] = (expires < now ? expires : now).AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds()
        };
        foreach (var (name, value) in identity.Claims) claims[name] = value;

        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = KeyId };
        var content = $"{Encode(header)}.{Encode(claims)}";
        var signature = (identity.IsSignedWithAnotherKey ? _otherKey : _key)
            .SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256);
        return $"{content}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>
    /// Sends every later request of <paramref name="client"/> as <paramref name="identity"/>, in place of the one before.
    /// </summary>
    public void SignIn(HttpClient client, TestIdentity identity) {
        ArgumentNullException.ThrowIfNull(client);
        client.DefaultRequestHeaders.Remove(TokenHeader);
        client.DefaultRequestHeaders.Add(TokenHeader, Sign(identity));
    }

    /// <summary>Stops publishing the key.</summary>
    public void Dispose() {
        _keys.Dispose();
        _key.Dispose();
        _otherKey.Dispose();
    }

    // One answer to every request, written by hand: no web server for a test package that depends on none.
    private async Task PublishAsync() {
        while (true) {
            try {
                using var client = await _keys.AcceptTcpClientAsync().ConfigureAwait(false);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 }) {
                    // The request's lines, up to the empty one.
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {_keySet.Length}\r\n"
                    + "Connection: close\r\n\r\n")).ConfigureAwait(false);
                await stream.WriteAsync(_keySet).ConfigureAwait(false);
            }
            catch (IOException) {
                // This client went away; the next one is asked.
            }
            catch (Exception exception) when (exception is SocketException or InvalidOperationException) {
                return; // disposed
            }
        }
    }

    private static byte[] KeySet(ECDsa key) {
        var point = key.ExportParameters(false).Q;
        return Encoding.UTF8.GetBytes(new JsonObject {
            ["keys"] = new JsonArray(new JsonObject {
                ["kty"] = "EC", ["use"] = "sig", ["alg"] = "ES256", ["crv"] = "P-256", ["kid"] = KeyId,
                ["x"] = Base64Url.EncodeToString(point.X), ["y"] = Base64Url.EncodeToString(point.Y)
            })
        }.ToJsonString());
    }

    private static string Encode(JsonObject json) {
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json.ToJsonString()));
    }
}

/// <summary>Who <see cref="TestIdentityProxy"/> signs in, or an identity a host has to refuse.</summary>
public sealed record TestIdentity {
    /// <summary>The person's stable id at the proxy, the claim <c>sub</c>.</summary>
    public required string Subject { get; init; }

    /// <summary>The name; the subject when none is given.</summary>
    public string? Name { get; init; }

    /// <summary>The e-mail address; <c>{subject}@example.com</c> when none is given.</summary>
    public string? Email { get; init; }

    /// <summary>The roles, the claim <c>roles</c>.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Further claims, or other values for the ones above.</summary>
    public IReadOnlyDictionary<string, string> Claims { get; init; } = new Dictionary<string, string>();

    /// <summary>How long the identity is valid from now; a negative time makes an expired one.</summary>
    public TimeSpan ValidFor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether it is signed for another application than the host, which must refuse it.</summary>
    public bool IsForAnotherApplication { get; init; }

    /// <summary>Whether it is signed with a key the proxy does not publish, so that the host must refuse it.</summary>
    public bool IsSignedWithAnotherKey { get; init; }
}
