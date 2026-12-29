using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>A URL a user entered is no way into the network of the host (spec 0159, FR-013 and FR-026 to FR-032, SC-004).</summary>
public sealed class GuardedHttpClientTests {
    private const string Name = "hooks.customer.example";
    private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

    private static readonly byte[] Body = """{"type":"invoice.paid"}"""u8.ToArray();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // What a user can type to name a place inside. The names answer what the resolver of a machine answers for them.
    public static TheoryData<string> PlacesInside => [
        "https://localhost/", "https://LOCALHOST/", "https://localhost./", "https://app.localhost/", "https://127.0.0.1/", "https://127.0.0.1./",
        "https://127.1/", "https://127.0.1/", "https://2130706433/", "https://0x7f000001/", "https://0x7f.0x0.0x0.0x1/", "https://0x7f.1/",
        "https://017700000001/", "https://0177.0.0.1/", "https://0177.0.0.01/", "https://0/", "https://0.0.0.0/", "https://10.0.0.5/",
        "https://10.5/", "https://172.16.0.1/", "https://172.31.255.254/", "https://192.168.1.1/", "https://192.168.257/", "https://169.254.169.254/latest/meta-data/",
        "https://2852039166/", "https://0xa9fea9fe/", "https://0251.0376.0251.0376/", "https://100.100.100.200/", "https://168.63.129.16/",
        "https://[::1]/", "https://[::]/", "https://[0:0:0:0:0:0:0:1]/", "https://[::ffff:127.0.0.1]/", "https://[::ffff:7f00:1]/",
        "https://[::127.0.0.1]/", "https://[fd00:ec2::254]/", "https://[fe80::1]/", "https://[64:ff9b::a00:5]/", "https://[2002:7f00:1::]/",
        "https://[2001:0:4136:e378:8000:63bf:80ff:fffe]/", "https://\uff11\uff12\uff17.0.0.1/", "https://127\u30020\u30020\u30021/",
        "https://\u2460\u2461\u2466.0.0.1/", "https://intranet/", "https://db.corp.example/", "https://both.customer.example/",
        "https://hooks.customer.example@127.0.0.1/", "https://hooks.customer.example\\@127.0.0.1/", "https://127.0.0.1#@hooks.customer.example/",
        "https://no-such-name.example/"
    ];

    public static TheoryData<string> RefusedAddresses => [
        "0.0.0.0", "0.1.2.3", "10.0.0.1", "10.255.255.255", "100.64.0.1", "100.127.255.255", "127.0.0.1", "127.255.255.254", "168.63.129.16",
        "169.254.169.254", "172.16.0.1", "172.31.255.255", "192.0.0.192", "192.0.2.1", "192.88.99.1", "192.168.0.1", "198.18.0.1", "198.19.255.255",
        "198.51.100.7", "203.0.113.9", "224.0.0.1", "239.255.255.250", "240.0.0.1", "255.255.255.255",
        "::", "::1", "::127.0.0.1", "::ffff:127.0.0.1", "::ffff:10.0.0.1", "::ffff:169.254.169.254", "::ffff:0:10.0.0.1", "64:ff9b::7f00:1",
        "64:ff9b:1::a00:1", "100::1", "2001::1", "2001:2::1", "2001:20::1", "2001:db8::1", "2002:a00:1::", "3fff::1", "5f00::1", "fc00::1",
        "fd00:ec2::254", "fe80::1", "fe80::1%1", "fec0::1", "ff02::1"
    ];

    [Theory]
    [MemberData(nameof(PlacesInside))]
    public async Task Spec0159_SC004_APlaceInside_IsRefusedWhenItIsEntered_AndWhenItIsCalled(string text) {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        var connector = Connector(rules, dialled);
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);

        if (rules.Read(text, out var entered) is null)
            await Assert.ThrowsAsync<AddressRefusedException>(() => connector.ResolveAsync(entered!.IdnHost, Ct));

        // As it would be called if it had come into the table some other way.
        if (Uri.TryCreate(text, UriKind.Absolute, out var url)) {
            var answer = await client.PostAsync(url, Body, [], Ct);
            Assert.Equal(GuardedCallProblem.Address, answer.Problem);
            Assert.Null(answer.Status);
        }

        Assert.Empty(dialled);
    }

    [Theory]
    [MemberData(nameof(RefusedAddresses))]
    public async Task Spec0159_FR027_ANameWithARefusedAddress_IsNotCalled_AlsoBesideAPublicOne(string address) {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        foreach (IPAddress[] answers in new IPAddress[][] {
                     [IPAddress.Parse(address)], [IPAddress.Parse("93.184.215.14"), IPAddress.Parse(address)]
                 }) {
            var connector = new GuardedConnector(rules, new Names { [Name] = answers }) { Dial = Record(dialled) };
            using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);
            Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
        }

        Assert.Empty(dialled);
    }

    [Theory]
    [InlineData("93.184.215.14")]
    [InlineData("1.1.1.1")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("172.32.0.1")]
    [InlineData("168.63.129.15")]
    [InlineData("223.255.255.255")]
    [InlineData("::ffff:1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4001:80b::200e")]
    public void Spec0159_FR027_APublicAddress_IsAllowed(string address) {
        Assert.True(new GuardedHttpRules().Allows(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("https://hooks.customer.example/a?b=c", null)]
    [InlineData("https://hooks.customer.example:443/", null)]
    [InlineData("https://b\u00fccher.example/hook", null)]
    [InlineData("https://1.example/", null)]
    [InlineData("http://hooks.customer.example/", "https://")]
    [InlineData("ftp://hooks.customer.example/", "https://")]
    [InlineData("file:///etc/passwd", "https://")]
    [InlineData("/hooks", "")]
    [InlineData("hooks.customer.example", "absolute")]
    [InlineData("", "absolute")]
    [InlineData("https://hooks.customer.example:8443/", "port 8443")]
    [InlineData("https://hooks.customer.example:80/", "port 80")]
    [InlineData("https://ada:secret@hooks.customer.example/", "password")]
    [InlineData("https://hooks.customer.example/#top", "fragment")]
    [InlineData("https://93.184.215.14/", "by a name")]
    public void Spec0159_FR026_WhatAUrlHasToBe(string text, string? problem) {
        var answer = new GuardedHttpRules().Read(text, out var url);
        if (problem is null) {
            Assert.Null(answer);
            Assert.NotNull(url);
        }
        else {
            Assert.Contains(problem, answer);
            Assert.Null(url);
        }
    }

    [Fact]
    public void Spec0159_FR026_AUrl_MayBeLong_ButNotEndless() {
        Assert.Null(new GuardedHttpRules().Read($"https://{Name}/{new string('a', 2000)}", out _));
        Assert.NotNull(new GuardedHttpRules().Read($"https://{Name}/{new string('a', 2048)}", out _));
    }

    [Fact]
    public async Task Spec0159_FR028_ANameThatChangesItsAddressAfterTheCheck_IsNotCalled() {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        var names = new Names { [Name] = [IPAddress.Parse("93.184.215.14")] };
        var connector = new GuardedConnector(rules, names) { Dial = Record(dialled) };
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);
        await connector.ResolveAsync(Name, Ct);

        names[Name] = [IPAddress.Loopback];

        Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
        Assert.Empty(dialled);
    }

    [Fact]
    public async Task Spec0159_FR028_TheAddressThatWasChecked_IsTheOneThatIsCalled_AndTheNameIsAskedOnce() {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        IPAddress[] addresses = [IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("93.184.215.14")];
        var names = new Names { [Name] = addresses };
        var connector = new GuardedConnector(rules, names) { Dial = Record(dialled) };
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);

        var answer = await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct);

        // Nobody answers in this test, so the second address had its turn as well.
        Assert.Equal(GuardedCallProblem.Connection, answer.Problem);
        Assert.Equal(addresses.Select(static address => new IPEndPoint(address, 443)), dialled);
        Assert.Equal(1, names.Asked);
    }

    [Fact]
    public async Task Spec0159_FR031_ANameThatDoesNotExist_LooksToAUserLikeOneThatIsRefused_AndTheLogTellsThemApart() {
        var rules = new GuardedHttpRules();
        var connector = Connector(rules, []);
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);

        var none = await client.PostAsync(new Uri("https://no-such-name.example/"), Body, [], Ct);
        var inner = await client.PostAsync(new Uri("https://db.corp.example/"), Body, [], Ct);

        Assert.Equal((GuardedCallProblem.Address, null), (none.Problem, none.Status));
        Assert.Equal((GuardedCallProblem.Address, null), (inner.Problem, inner.Status));
        Assert.Equal((null, null), (none.TookForUser, inner.TookForUser));
        Assert.Contains("HostNotFound", none.Detail);
        Assert.Contains("10.0.0.5", inner.Detail);
    }

    [Fact]
    public async Task Spec0159_FR012_FR029_FR032_TheRequest_HasTheNameOfTheUrl_AndNoHeaderThatTellsOfTheApplication() {
        await using var server = new TlsServer(Name, Ok);
        using var client = Client(server);
        using var activity = new Activity("a request of the application").SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = "vendor=1";
        activity.AddBaggage("user", "ada");
        activity.Start();

        var answer = await client.PostAsync(new Uri($"https://{Name}:{server.Port}/hooks/acme?x=1"), Body,
            [new("webhook-id", "0193f2c4"), new("webhook-signature", "v1,abc v1,def")], Ct);

        Assert.Equal((200, null), (answer.Status, answer.Problem));
        Assert.Equal(Name, server.AskedName);
        // HTTP/3 would not go through the callback that checks the address, so nothing above HTTP/1.1 is offered.
        Assert.NotEqual(SslApplicationProtocol.Http2, server.Protocol);
        var lines = Assert.Single(server.Requests).Split("\r\n");
        Assert.Equal("POST /hooks/acme?x=1 HTTP/1.1", lines[0]);
        Assert.Equal([
            "content-length: 23", "content-type: application/json", $"host: {Name}:{server.Port}", "user-agent: Webhooks/1.0", "webhook-id: 0193f2c4",
            "webhook-signature: v1,abc v1,def"
        ], lines[1..^2].Select(static line => line[..line.IndexOf(':')].ToLowerInvariant() + line[line.IndexOf(':')..]).Order(StringComparer.Ordinal));
        Assert.Equal(Encoding.UTF8.GetString(Body), lines[^1]);
    }

    [Fact]
    public async Task Spec0159_FR013_ARedirect_IsAnAnswer_AndIsNotFollowed() {
        // One .NET would follow: from https to https, to a server with a certificate that is trusted.
        await using var inner = new TlsServer(Name, Ok);
        await using var server = new TlsServer(Name,
            $"HTTP/1.1 307 Temporary Redirect\r\nLocation: https://{Name}:{inner.Port}/admin\r\nContent-Length: 0\r\n\r\n");
        using var client = Client(server, alsoTrusted: inner);

        Assert.Equal(307, (await client.PostAsync(Url(server), Body, [], Ct)).Status);
        Assert.Equal(0, inner.Connections);
    }

    [Fact]
    public async Task Spec0159_FR029_ACertificateForAnotherName_OrOfNobodyKnown_EndsTheCall() {
        await using var other = new TlsServer("other.example", Ok);
        using (var trusts = Client(other)) Assert.Equal(GuardedCallProblem.Certificate, (await trusts.PostAsync(Url(other), Body, [], Ct)).Problem);

        await using var unknown = new TlsServer(Name, Ok);
        using (var trustsNobody = Client(unknown, trust: false))
            Assert.Equal(GuardedCallProblem.Certificate, (await trustsNobody.PostAsync(Url(unknown), Body, [], Ct)).Problem);

        Assert.Empty(other.Requests);
        Assert.Empty(unknown.Requests);
    }

    [Fact]
    public async Task Spec0159_FR028_TheUrlsInACertificate_AreNotCalled() {
        // Whoever makes a certificate writes any URL into it, and .NET would fetch the issuer from there before it trusts anything.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "On macOS and Windows the system builds the chain, in a process of its own.");
        await using var inner = new TlsServer("inner", Ok, isTls: false);
        await using var server = new TlsServer(Name, Ok, issuerUrl: $"http://127.0.0.1:{inner.Port}/");
        using var client = Client(server, trust: false);
        Assert.Equal(GuardedCallProblem.Certificate, (await client.PostAsync(Url(server), Body, [], Ct)).Problem);
        Assert.Equal(0, inner.Connections);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://proxy.example:3128")]
    public void Spec0159_FR028_TheChainOfACertificate_IsBuiltWithoutTheNetwork_AlsoBehindAProxy(string? proxy) {
        var rules = new GuardedHttpRules { Proxy = proxy is null ? null : new Uri(proxy) };
        using var handler = GuardedHttpClient.CreateHandler(rules, Connector(rules, []));
        var policy = handler.SslOptions.CertificateChainPolicy!;
        Assert.Equal((true, X509RevocationMode.NoCheck), (policy.DisableCertificateDownloads, policy.RevocationMode));
    }

    [Fact]
    public async Task Spec0159_FR013_AServerThatDoesNotAnswer_HasFifteenSeconds() {
        await using var server = new TlsServer(Name, static (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var clock = new FakeTimeProvider();
        using var client = Client(server, clock: clock);

        var call = client.PostAsync(Url(server), Body, [], Ct);
        await server.GotRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.False(call.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        var answer = await call.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal((GuardedCallProblem.Time, null), (answer.Problem, answer.Status));
        Assert.Equal(TimeSpan.FromSeconds(15), answer.Took);
    }

    [Fact]
    public async Task Spec0159_FR030_AnAnswerWithoutAnEnd_IsNotRead_AndItsConnectionIsClosed() {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TlsServer(Name, async (stream, ct) => {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray(), ct);
            var chunk = Encoding.ASCII.GetBytes($"4000\r\n{new string('x', 0x4000)}\r\n");
            try {
                while (true) await stream.WriteAsync(chunk, ct);
            }
            catch (IOException) {
                closed.SetResult();
                throw;
            }
        });
        using var client = Client(server);

        Assert.Equal(200, (await client.PostAsync(Url(server), Body, [], Ct)).Status);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Spec0159_FR030_TheBodyOfAnAnswer_IsNotWaitedFor_SoItsConnectionIsNotUsedAgain() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new TlsServer(Name, async (stream, ct) => {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n"u8.ToArray(), ct);
            await release.Task.WaitAsync(ct);
            await stream.WriteAsync("body"u8.ToArray(), ct);
        });
        using var client = Client(server);

        await client.PostAsync(Url(server), Body, [], Ct);
        release.SetResult();
        await Task.Delay(200, Ct);
        await client.PostAsync(Url(server), Body, [], Ct);

        Assert.Equal(2, server.Connections);
    }

    [Fact]
    public async Task Spec0159_FR030_WhatAServerWritesInPlaceOfAnAnswer_IsNotKept() {
        foreach (var answer in new[] { "SSH-2.0-OpenSSH_9.6 inner-host-7\r\n\r\n", "HTTP/1.1 200 OK\r\ninner-host-7\r\n\r\n" }) {
            await using var server = new TlsServer(Name, answer);
            using var client = Client(server);
            var got = await client.PostAsync(Url(server), Body, [], Ct);
            Assert.Equal(GuardedCallProblem.Connection, got.Problem);
            Assert.DoesNotContain("inner-host-7", got.Detail);
            Assert.Contains(nameof(HttpRequestError.InvalidResponse), got.Detail);
        }
    }

    [Fact]
    public async Task ACookie_IsNotKept() {
        await using var server = new TlsServer(Name, "HTTP/1.1 200 OK\r\nSet-Cookie: id=1; Path=/\r\nContent-Length: 0\r\n\r\n");
        using var client = Client(server);
        await client.PostAsync(Url(server), Body, [], Ct);
        await client.PostAsync(Url(server), Body, [], Ct);
        Assert.DoesNotContain("cookie", server.Requests[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Spec0159_FR030_AnAnswerWithEndlessHeaders_IsNoAnswer() {
        await using var server = new TlsServer(Name, $"HTTP/1.1 200 OK\r\nX-Long: {new string('x', 40_000)}\r\nContent-Length: 0\r\n\r\n");
        using var client = Client(server);
        Assert.Equal(GuardedCallProblem.Connection, (await client.PostAsync(Url(server), Body, [], Ct)).Problem);
    }

    [Fact]
    public async Task ASecondCall_UsesTheConnectionAgain_WhichLivesAMinuteAtMost() {
        await using var server = new TlsServer(Name, Ok);
        using var client = Client(server);

        await client.PostAsync(Url(server), Body, [], Ct);
        await client.PostAsync(Url(server), Body, [], Ct);

        Assert.Equal((1, 2), (server.Connections, server.Requests.Count));
        using var handler = GuardedHttpClient.CreateHandler(new GuardedHttpRules(), Connector(new GuardedHttpRules(), []));
        // From the end of the handshake, which has five seconds with the check of the address: a minute since the check.
        Assert.Equal(TimeSpan.FromMinutes(1), handler.PooledConnectionLifetime + handler.ConnectTimeout);
    }

    [Theory]
    [InlineData("Retry-After: 120", 120)]
    [InlineData("Retry-After: Sun, 08 Mar 2026 09:02:00 GMT", 120)]
    [InlineData("Retry-After: Sun, 08 Mar 2026 08:00:00 GMT", null)]
    [InlineData("Retry-After: soon", null)]
    [InlineData("X-Other: 1", null)]
    public async Task Spec0159_FR016_HowLongTheServerWantsToRest(string header, int? seconds) {
        await using var server = new TlsServer(Name, $"HTTP/1.1 429 Too Many Requests\r\n{header}\r\nContent-Length: 0\r\n\r\n");
        using var client = Client(server, clock: new FakeTimeProvider(new DateTimeOffset(2026, 3, 8, 9, 0, 0, TimeSpan.Zero)));

        var answer = await client.PostAsync(Url(server), Body, [], Ct);

        Assert.Equal((429, seconds), (answer.Status, (int?)answer.RetryAfter?.TotalSeconds));
    }

    [Fact]
    public async Task AServerThatIsNotThere_OrEndsTheConnection_IsAProblemOfTheConnection() {
        await using var server = new TlsServer(Name, static (stream, _) => {
            stream.Dispose();
            return Task.CompletedTask;
        });
        using (var client = Client(server)) Assert.Equal(GuardedCallProblem.Connection, (await client.PostAsync(Url(server), Body, [], Ct)).Problem);

        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var rules = Inside(port);
        using var nobody = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, new GuardedConnector(rules, ToLoopback())), TimeProvider.System);
        Assert.Equal(GuardedCallProblem.Connection, (await nobody.PostAsync(new Uri($"https://{Name}:{port}/"), Body, [], Ct)).Problem);
    }

    [Fact]
    public async Task ACallThatIsCancelled_Throws() {
        await using var server = new TlsServer(Name, static (_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var client = Client(server);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = client.PostAsync(Url(server), Body, [], stop.Token);
        await server.GotRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ACallThatFailsWhileItIsCancelled_ThrowsTheCancellation_AndNoMessageOfTheNetwork() {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = new GuardedHttpClient(new GuardedHttpRules(), new FailsOnceCancelled(stop), TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PostAsync(new Uri($"https://{Name}/"), Body, [], stop.Token));
    }

    [Fact]
    public async Task Spec0159_FR027_ANameWithoutAnAddress_OrLongerThanANameCanBe_IsRefused() {
        var rules = new GuardedHttpRules();
        await Assert.ThrowsAsync<AddressRefusedException>(() => new GuardedConnector(rules, new Names { [Name] = [] }).ResolveAsync(Name, Ct));
        // Refused by .NET before anybody is asked.
        var endless = string.Join('.', Enumerable.Repeat(new string('a', 60), 5));
        await Assert.ThrowsAsync<AddressRefusedException>(() => new GuardedConnector(rules, new SystemNameResolver()).ResolveAsync(endless, Ct));
    }

    [Fact]
    public async Task OfAThousandAddresses_FourAreTried_AndAllAreChecked() {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        var addresses = Enumerable.Range(0, 1000).Select(static number => new IPAddress([93, 184, (byte)(number / 256), (byte)(number % 256)])).ToArray();
        var names = new Names { [Name] = addresses };
        using var client = new GuardedHttpClient(rules,
            GuardedHttpClient.CreateHandler(rules, new GuardedConnector(rules, names) { Dial = Record(dialled) }), TimeProvider.System);

        Assert.Equal(GuardedCallProblem.Connection, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
        Assert.Equal(GuardedConnector.MaxDialled, dialled.Count);

        names[Name] = [.. addresses, IPAddress.Loopback];
        Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
    }

    [Fact]
    public async Task AnAddressThatDoesNotAnswer_LeavesTimeForTheNext_AndAnIPv4AddressInIPv6IsCalledAsWhatItIs() {
        var dialled = new List<IPEndPoint>();
        var rules = new GuardedHttpRules();
        var connector = new GuardedConnector(rules, new Names { [Name] = [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("::ffff:1.1.1.1")] }) {
            Dial = async (address, ct) => {
                dialled.Add(address);
                if (dialled.Count == 1) await Task.Delay(Timeout.Infinite, ct);
                throw new SocketException((int)SocketError.ConnectionRefused);
            }
        };
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, connector), TimeProvider.System);

        Assert.Equal(GuardedCallProblem.Connection, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
        Assert.Equal([IPAddress.Parse("93.184.215.14"), IPAddress.Parse("1.1.1.1")], dialled.Select(static address => address.Address));
    }

    [Fact]
    public void Spec0159_FR028_AProxyOfTheEnvironment_IsNotUsed() {
        using var handler = GuardedHttpClient.CreateHandler(new GuardedHttpRules(), Connector(new GuardedHttpRules(), []));
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task Spec0159_FR028_AProxyTheHostNames_MakesTheConnection_AndResolvesTheName() {
        await using var proxy = new TlsServer("proxy", "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", isTls: false);
        var rules = new GuardedHttpRules { Proxy = new Uri($"http://ada:p%40ss@127.0.0.1:{proxy.Port}") };
        var names = new Names();
        using var client = new GuardedHttpClient(rules, GuardedHttpClient.CreateHandler(rules, new GuardedConnector(rules, names)), TimeProvider.System);

        Assert.Equal(GuardedCallProblem.Connection, (await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct)).Problem);
        Assert.StartsWith($"CONNECT {Name}:443 ", proxy.Requests[0]);
        Assert.Equal(0, names.Asked);

        // The form of the URL is still checked here.
        Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri("https://10.0.0.5/"), Body, [], Ct)).Problem);
        Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri($"https://{Name}:8443/"), Body, [], Ct)).Problem);
        // A proxy may read these as an address, and nobody else checks them here.
        foreach (var url in new[] { "https://127.0.0.1./", "https://2130706433./", "https://0x7f.1./", "https://app.10/" })
            Assert.Equal(GuardedCallProblem.Address, (await client.PostAsync(new Uri(url), Body, [], Ct)).Problem);
        Assert.Single(proxy.Requests);
    }

    [Fact]
    public async Task TheProxy_GetsItsPassword_AndNoMessageHasIt() {
        TlsServer? proxy = null;
        await using var started = proxy = new TlsServer("proxy", async (stream, ct) =>
            await stream.WriteAsync(Encoding.ASCII.GetBytes(proxy!.Requests[^1].Contains("Proxy-Authorization: Basic YWRhOnBAc3M=")
                ? "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                : "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"proxy\"\r\nContent-Length: 0\r\n\r\n"), ct), isTls: false);
        var rules = new GuardedHttpRules { Proxy = new Uri($"http://ada:p%40ss@127.0.0.1:{proxy.Port}") };
        using var handler = GuardedHttpClient.CreateHandler(rules, new GuardedConnector(rules, new Names()));
        using var client = new GuardedHttpClient(rules, handler, TimeProvider.System);

        var answer = await client.PostAsync(new Uri($"https://{Name}/"), Body, [], Ct);

        Assert.Equal((GuardedCallProblem.Connection, 2), (answer.Problem, proxy.Requests.Count));
        Assert.DoesNotContain("p%40ss", answer.Detail);
        Assert.Equal("", ((WebProxy)handler.Proxy!).Address!.UserInfo);
    }

    private static Uri Url(TlsServer server) {
        return new Uri($"https://{Name}:{server.Port}/hooks");
    }

    // The loopback as a network the host allows, which is what the tests need to have a server at all.
    private static GuardedHttpRules Inside(int port) {
        return new GuardedHttpRules { AllowedNetworks = [IPNetwork.Parse("127.0.0.0/8")], AllowedPorts = [port] };
    }

    private static Names ToLoopback() {
        return new Names { [Name] = [IPAddress.Loopback] };
    }

    private static GuardedHttpClient Client(TlsServer server, bool trust = true, TimeProvider? clock = null, TlsServer? alsoTrusted = null) {
        var rules = Inside(server.Port);
        var handler = GuardedHttpClient.CreateHandler(rules, new GuardedConnector(rules, ToLoopback()));
        if (trust) {
            // The policy of the client with one change, so that the rest of it is what is tested.
            var policy = handler.SslOptions.CertificateChainPolicy!;
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(server.Certificate.RawData));
            if (alsoTrusted is not null) policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(alsoTrusted.Certificate.RawData));
        }

        return new GuardedHttpClient(rules, handler, clock ?? TimeProvider.System);
    }

    private static GuardedConnector Connector(GuardedHttpRules rules, List<IPEndPoint> dialled) {
        return new GuardedConnector(rules, new Names {
            [Name] = [IPAddress.Parse("93.184.215.14")],
            ["localhost"] = [IPAddress.IPv6Loopback, IPAddress.Loopback], ["localhost."] = [IPAddress.Loopback], ["app.localhost"] = [IPAddress.Loopback],
            ["intranet"] = [IPAddress.Parse("192.168.1.20")], ["db.corp.example"] = [IPAddress.Parse("10.0.0.5")],
            ["both.customer.example"] = [IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.0.0.5")]
        }) { Dial = Record(dialled) };
    }

    private static Func<IPEndPoint, CancellationToken, ValueTask<Stream>> Record(List<IPEndPoint> dialled) {
        return (address, _) => {
            dialled.Add(address);
            throw new SocketException((int)SocketError.ConnectionRefused);
        };
    }

    private sealed class FailsOnceCancelled(CancellationTokenSource stop) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            await stop.CancelAsync();
            throw new HttpRequestException("10.0.0.5 hung up");
        }
    }

    /// <summary>A resolver with the names of a test, which reads an address as the resolver of a machine does.</summary>
    private sealed class Names : Dictionary<string, IPAddress[]>, INameResolver {
        public Names() : base(StringComparer.OrdinalIgnoreCase) { }

        public int Asked { get; private set; }

        public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) {
            Asked++;
            if (TryGetValue(name, out var addresses)) return Task.FromResult(addresses);
            return IPAddress.TryParse(name, out var address)
                ? Task.FromResult<IPAddress[]>([address])
                : throw new SocketException((int)SocketError.HostNotFound);
        }
    }
}
