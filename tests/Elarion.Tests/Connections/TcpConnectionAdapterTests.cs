using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Elarion.Connections.Tcp;
using Elarion.Connections.Simulation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>
/// Covers the TCP adapter: framer mechanics (partial delivery, multiple messages per chunk, noise skip),
/// the listener end-to-end over real loopback sockets (framed challenge/response handshake, echo, registry
/// lifecycle), the dialer with reconnect after the peer drops, and the idle hook firing a protocol
/// keepalive on a silent link.
/// </summary>
public sealed class TcpConnectionAdapterTests {
    [Fact]
    public void LengthPrefixedFramer_HandlesPartialAndBackToBackMessages() {
        var framer = new LengthPrefixedTcpFramer();
        var writer = new ArrayBufferWriter<byte>();
        framer.WriteMessage(new byte[] { 1, 2, 3 }, writer);
        framer.WriteMessage(new byte[] { 9 }, writer);
        var wire = writer.WrittenMemory;

        framer.TryReadMessage(wire[..3], out _, out _).Should().BeFalse();
        framer.TryReadMessage(wire[..6], out _, out _).Should().BeFalse();

        framer.TryReadMessage(wire, out var consumed, out var first).Should().BeTrue();
        consumed.Should().Be(7);
        first.ToArray().Should().Equal(1, 2, 3);

        framer.TryReadMessage(wire[consumed..], out var consumedSecond, out var second).Should().BeTrue();
        consumedSecond.Should().Be(5);
        second.ToArray().Should().Equal(9);
    }

    [Fact]
    public void DelimitedFramer_SkipsNoiseBeforeStart_AndRoundTrips() {
        var framer = new DelimitedTcpFramer((byte)'>', (byte)'<');
        var wire = Encoding.UTF8.GetBytes("garbage<hello>");

        framer.TryReadMessage(wire, out var consumed, out var message).Should().BeTrue();
        consumed.Should().Be(wire.Length);
        Encoding.UTF8.GetString(message.Span).Should().Be("hello");

        var writer = new ArrayBufferWriter<byte>();
        framer.WriteMessage(Encoding.UTF8.GetBytes("out"), writer);
        Encoding.UTF8.GetString(writer.WrittenSpan).Should().Be("<out>");
    }

    [Fact]
    public void DelimitedFramer_WriteMessage_RejectsPayloadContainingTheEndDelimiter() {
        var framer = new DelimitedTcpFramer((byte)'\n');
        var writer = new ArrayBufferWriter<byte>();
        var payload = Encoding.UTF8.GetBytes("first\nsecond");

        // Silently emitting the delimiter would make the peer parse one message as two — fail loud instead.
        var write = () => framer.WriteMessage(payload, writer);
        write.Should().Throw<ArgumentException>().WithMessage("*end delimiter*");
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public void DelimitedFramer_WriteMessage_RejectsPayloadContainingTheStartDelimiter() {
        var framer = new DelimitedTcpFramer((byte)'>', (byte)'<');
        var writer = new ArrayBufferWriter<byte>();
        var payload = Encoding.UTF8.GetBytes("tele<gram");

        var write = () => framer.WriteMessage(payload, writer);
        write.Should().Throw<ArgumentException>().WithMessage("*start delimiter*");
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public void DelimitedFramer_ConsumesNoiseEvenWithoutACompleteMessage() {
        var framer = new DelimitedTcpFramer((byte)'>', (byte)'<');

        // Pure noise, no start byte: fully consumed so it can never accumulate against the size cap.
        var noise = Encoding.UTF8.GetBytes("static......");
        framer.TryReadMessage(noise, out var consumed, out _).Should().BeFalse();
        consumed.Should().Be(noise.Length);

        // Noise followed by an incomplete message: the noise is dropped, the partial message kept.
        var partial = Encoding.UTF8.GetBytes("zzz<hel");
        framer.TryReadMessage(partial, out consumed, out _).Should().BeFalse();
        consumed.Should().Be(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Reader_FragmentedVariableLengthHeaderAtEveryBoundary_AndBackToBackFrames(int firstChunkLength) {
        var frame = new VariableHeaderTcpFramer();
        var writer = new ArrayBufferWriter<byte>();
        frame.WriteMessage([1, 2], writer);
        frame.WriteMessage([3], writer);
        var wire = writer.WrittenMemory.ToArray();
        await using var stream = new ChunkedReadStream(wire[..firstChunkLength], wire[firstChunkLength..]);
        var reader = new TcpMessageReader(stream, frame, 16, 1);

        (await reader.ReadAsync(TestContext.Current.CancellationToken))!.Value.ToArray().Should().Equal(1, 2);
        (await reader.ReadAsync(TestContext.Current.CancellationToken))!.Value.ToArray().Should().Equal(3);
    }

    [Fact]
    public async Task Reader_ExactlyAtTotalWireLimit_Succeeds() {
        var framer = new LengthPrefixedTcpFramer();
        var writer = new ArrayBufferWriter<byte>();
        framer.WriteMessage([1, 2, 3, 4], writer);
        await using var stream = new ChunkedReadStream(writer.WrittenMemory.ToArray());
        var reader = new TcpMessageReader(stream, framer, 8, 3);

        (await reader.ReadAsync(TestContext.Current.CancellationToken))!.Value.ToArray().Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task Reader_PrefixOrHeaderPushingTotalWireBytesOverLimit_IsRejected() {
        var framer = new LengthPrefixedTcpFramer();
        var writer = new ArrayBufferWriter<byte>();
        framer.WriteMessage([1, 2, 3, 4], writer);
        await using var stream = new ChunkedReadStream(writer.WrittenMemory.ToArray());
        var reader = new TcpMessageReader(stream, framer, 7, 3);

        var read = async () => await reader.ReadAsync(TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<TcpMessageTooLargeException>();
    }

    [Fact]
    public async Task Reader_OneChunkOversizedFrame_IsCappedBeforeFramerCanCompleteIt() {
        var framer = new CompleteFrameFramer();
        await using var stream = new ChunkedReadStream([1, 2, 3, 4, 5]);
        var reader = new TcpMessageReader(stream, framer, 4, 4);

        var read = async () => await reader.ReadAsync(TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<TcpMessageTooLargeException>();
        stream.ReadRequests.Should().ContainSingle().Which.Should().Be(4);
    }

    [Theory]
    [InlineData(FramerViolation.NegativeConsumed)]
    [InlineData(FramerViolation.ConsumedPastAvailable)]
    [InlineData(FramerViolation.ZeroConsumedComplete)]
    [InlineData(FramerViolation.MessageBeyondConsumed)]
    public async Task Reader_RejectsMalformedCustomFramerResults(FramerViolation violation) {
        await using var stream = new ChunkedReadStream([1, 2]);
        var reader = new TcpMessageReader(stream, new MalformedTcpFramer(violation), 8, 2);

        var read = async () => await reader.ReadAsync(TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<TcpMessageFramingException>();
    }

    [Fact]
    public async Task Reader_AcceptsFramerOwnedMessageMemory() {
        // A transforming (e.g. decrypting) framer cannot return a slice of the receive buffer — its
        // message is the decoded payload from its own memory. That is contract, not a violation.
        await using var stream = new ChunkedReadStream([1, 2]);
        var reader = new TcpMessageReader(stream, new MalformedTcpFramer(FramerViolation.None), 8, 2);

        (await reader.ReadAsync(TestContext.Current.CancellationToken))!.Value.ToArray().Should().Equal(9);
    }

    [Fact]
    public async Task Reader_AtLimitIncompleteData_DoesNotReadOrAllocateBeyondCap() {
        await using var stream = new RecordingReadStream([1, 2, 3, 4]);
        var reader = new TcpMessageReader(stream, new NeverCompleteFramer(), 4, 1);

        var read = async () => await reader.ReadAsync(TestContext.Current.CancellationToken);
        await read.Should().ThrowAsync<TcpMessageTooLargeException>();
        stream.ReadRequests.Should().Equal(1, 1, 2);
        reader.BufferCapacity.Should().Be(4);
    }

    [Fact]
    public async Task Listener_HandshakeRegistryEchoAndTeardown() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync(ct);
        using var client = await host.ConnectAsync(ct);
        var stream = client.GetStream();

        (await ReadLineAsync(stream, ct)).Should().Be("challenge");
        await WriteLineAsync(stream, "device:tcp-1", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("welcome");

        var connected = (await host.Observer.Connected.Task.WaitAsync(ct)).Connection;
        connected.PrincipalId.Should().Be("tcp-1");
        connected.Transport.Should().Be("tcp");
        host.Registry.GetForPrincipal("tcp-1").Should().ContainSingle();

        await WriteLineAsync(stream, "ping", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("echo:ping");

        client.Close();
        await host.Observer.Disconnected.Task.WaitAsync(ct);
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Listener_RejectedHandshake_RegistersNothing() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync(ct);
        using var client = await host.ConnectAsync(ct);
        var stream = client.GetStream();

        (await ReadLineAsync(stream, ct)).Should().Be("challenge");
        await WriteLineAsync(stream, "intruder", ct);

        (await ReadLineAsync(stream, ct)).Should().BeNull();
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Listener_IdleHook_SendsProtocolKeepaliveOnSilentLink() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync(ct, TimeSpan.FromMilliseconds(50));
        using var client = await host.ConnectAsync(ct);
        var stream = client.GetStream();

        (await ReadLineAsync(stream, ct)).Should().Be("challenge");
        await WriteLineAsync(stream, "device:tcp-idle", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("welcome");
        await host.Observer.Connected.Task.WaitAsync(ct);

        // Send nothing: the idle window elapses and the codec's OnIdleAsync pushes its keepalive.
        (await ReadLineAsync(stream, ct)).Should().Be("idle-poll");
    }

    [Fact]
    public async Task TinyInitialBuffers_GrowThroughTheEchoRoundTrip() {
        var ct = TestContext.Current.CancellationToken;
        // Deliberately smaller than the handshake lines and the payload: exercises the read-buffer growth
        // and the send-buffer growth paths that the defaults normally hide.
        await using var host = await StartListenerHostAsync<ChallengeTcpHandler>(ct, configure: o => {
            o.InitialReadBufferBytes = 4;
            o.InitialSendBufferBytes = 4;
        });
        using var client = await host.ConnectAsync(ct);
        var stream = client.GetStream();

        (await ReadLineAsync(stream, ct)).Should().Be("challenge");
        await WriteLineAsync(stream, "device:tcp-grow", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("welcome");
        await host.Observer.Connected.Task.WaitAsync(ct);

        var payload = new string('y', 500);
        await WriteLineAsync(stream, payload, ct);
        (await ReadLineAsync(stream, ct)).Should().Be("echo:" + payload);
    }

    [Fact]
    public async Task PerConnectionSettings_ServeDifferentFramingsOnOneEndpoint() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync<MultiFramingHandler>(ct);

        // First connection: inherits the endpoint's newline framing, tagged per-connection.
        using (var lines = await host.ConnectAsync(ct)) {
            var stream = lines.GetStream();
            (await ReadLineAsync(stream, ct)).Should().Be("challenge");
            await WriteLineAsync(stream, "device:lines-1", ct);
            (await ReadLineAsync(stream, ct)).Should().Be("welcome");
            (await host.Observer.Connected.Task.WaitAsync(ct)).Connection.Transport.Should().Be("tcp-lines");

            await WriteLineAsync(stream, "ping", ct);
            (await ReadLineAsync(stream, ct)).Should().Be("echo:ping");
        }

        await host.Observer.Disconnected.Task.WaitAsync(ct);
        host.Observer.Reset();

        // Second connection, same endpoint: the handler's per-connection settings switch it to '|' framing
        // (the binding-configuration shape — the framer applies from the very first handshake byte).
        using var pipes = await host.ConnectAsync(ct);
        var pipeStream = pipes.GetStream();
        (await ReadUntilAsync(pipeStream, (byte)'|', ct)).Should().Be("challenge");
        await pipeStream.WriteAsync(Encoding.UTF8.GetBytes("device:pipes-1|"), ct);
        (await ReadUntilAsync(pipeStream, (byte)'|', ct)).Should().Be("welcome");
        var connected = (await host.Observer.Connected.Task.WaitAsync(ct)).Connection;
        connected.Transport.Should().Be("tcp-pipes");
        connected.RemoteAddress.Should().Be(IPAddress.Loopback, "a rate limit counts a client that is not signed in by it");

        await pipeStream.WriteAsync(Encoding.UTF8.GetBytes("ping|"), ct);
        (await ReadUntilAsync(pipeStream, (byte)'|', ct)).Should().Be("echo:ping");
    }

    [Fact]
    public async Task PerConnectionFramer_NegotiatedSwitch_IsReachableFromHandshakeAndProtocol() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync<NegotiatedScramblingHandler>(ct);
        using var client = await host.ConnectAsync(ct);
        var stream = client.GetStream();

        // Handshake and mode negotiation run in plaintext framing (the session's framer, unswitched).
        (await ReadLineAsync(stream, ct)).Should().Be("challenge");
        await WriteLineAsync(stream, "device:secure-1", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("welcome");
        await host.Observer.Connected.Task.WaitAsync(ct);

        // "go-secure" is acknowledged in plaintext, then the codec flips the session's stateful framer:
        // every later frame's payload is transformed on the wire in both directions, while the delimiter
        // stays structural.
        await WriteLineAsync(stream, "go-secure", ct);
        (await ReadLineAsync(stream, ct)).Should().Be("ok");

        await stream.WriteAsync(Scramble("ping"), ct);
        var reply = await ReadRawUntilAsync(stream, (byte)'\n', ct);
        if (reply is null) {
            var reason = await host.Handler<NegotiatedScramblingHandler>().Protocol!.Closed.Task.WaitAsync(ct);
            Assert.Fail($"The server closed the connection instead of echoing: {reason}");
        }

        Descramble(reply).Should().Be("echo:ping");
    }

    [Fact]
    public async Task Codec_OnClosedAsync_HearsThatTheClientClosed() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var handler = new ClosureRecordingHandler();

        await using (var link = InMemoryTcpLink.Start(handler, registry,
                         o => o.Framer = new DelimitedTcpFramer((byte)'\n'))) {
            (await link.Client.ReceiveTextAsync(ct)).Should().Be("challenge");
            await link.Client.SendTextAsync("device:closed-1", ct);
            (await link.Client.ReceiveTextAsync(ct)).Should().Be("welcome");
            await link.ServerConnection.WaitAsync(ct);
        }

        // Disposing the link closes the client end: the server observes EOF — a clean close.
        var (connection, end) = await handler.Protocol!.Closed.Task.WaitAsync(ct);
        connection.PrincipalId.Should().Be("closed-1");
        end.Should().Be(ClientConnectionEnd.ByClient);
    }

    [Fact]
    public async Task Codec_OnClosedAsync_ReceivesTheTerminatingFailure_AndItsOwnThrowNeverBreaksTeardown() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var handler = new ClosureRecordingHandler(true, true);

        await using var link = InMemoryTcpLink.Start(handler, registry,
            o => o.Framer = new DelimitedTcpFramer((byte)'\n'));
        (await link.Client.ReceiveTextAsync(ct)).Should().Be("challenge");
        await link.Client.SendTextAsync("device:closed-2", ct);
        (await link.Client.ReceiveTextAsync(ct)).Should().Be("welcome");
        await link.ServerConnection.WaitAsync(ct);

        // The codec throws on this message: the connection tears down with that failure as the reason.
        await link.Client.SendTextAsync("boom", ct);
        var (_, end) = await handler.Protocol!.Closed.Task.WaitAsync(ct);
        end.Failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("codec parse failure");

        // The recording OnClosedAsync itself threw — unregistration must still complete.
        await link.ServerCompletion.WaitAsync(ct);
        registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task CriticalProtocolInitialization_FailureUnregistersBeforeFramedMessages() {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddElarionConnections();
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var handler = new OpeningFailureTcpHandler();
        await using var link =
            InMemoryTcpLink.Start(handler, registry, o => o.Framer = new DelimitedTcpFramer((byte)'\n'));

        (await link.Client.ReceiveTextAsync(ct)).Should().Be("challenge");
        await link.Client.SendTextAsync("device:opening", ct);
        (await link.Client.ReceiveTextAsync(ct)).Should().Be("welcome");
        await link.ServerCompletion.WaitAsync(ct);

        handler.Protocol!.Opened.Should().Be(1);
        handler.Protocol.Messages.Should().Be(0);
        registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Listener_MaxConcurrentConnections_ShedsExcessAndRecoversWhenASlotFrees() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartListenerHostAsync<ChallengeTcpHandler>(
            ct, configure: o => o.MaxConcurrentConnections = 1);
        using var first = await host.ConnectAsync(ct);
        var firstStream = first.GetStream();
        (await ReadLineAsync(firstStream, ct)).Should().Be("challenge");
        await WriteLineAsync(firstStream, "device:cap-1", ct);
        (await ReadLineAsync(firstStream, ct)).Should().Be("welcome");
        await host.Observer.Connected.Task.WaitAsync(ct);

        // At the cap: the next socket is accepted and immediately closed — EOF (or a reset) before any
        // challenge, and nothing registers.
        using (var shed = await host.ConnectAsync(ct)) {
            string? line = null;
            try {
                line = await ReadLineAsync(shed.GetStream(), ct);
            }
            catch (IOException) {
                // A reset instead of a graceful FIN also proves the shed.
            }

            line.Should().BeNull();
        }

        host.Registry.Connections.Should().ContainSingle();

        // Freeing the slot lets the endpoint serve again (the runner-exit decrement is asynchronous, so
        // poll until the fresh connect is served).
        first.Close();
        await host.Observer.Disconnected.Task.WaitAsync(ct);
        while (true) {
            using var retry = await host.ConnectAsync(ct);
            string? line = null;
            try {
                line = await ReadLineAsync(retry.GetStream(), ct);
            }
            catch (IOException) {
            }

            if (line == "challenge") break;

            await Task.Delay(10, ct);
        }
    }

    [Fact]
    public async Task DynamicEndpoints_SynchronousApplyFailure_LeavesNoZombieEntry() {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddElarionTcpConnectionEndpoints();
        // ChallengeTcpHandler is deliberately NOT registered: the loop factory throws synchronously.
        await using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<TcpConnectionEndpoints>();

        try {
            var apply = async () => await endpoints.ApplyListenerAsync<ChallengeTcpHandler>("bind-broken", o => {
                o.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                o.Framer = new DelimitedTcpFramer((byte)'\n');
            }, ct);
            await apply.Should().ThrowAsync<InvalidOperationException>();

            // The failed apply left nothing behind — no entry stuck in Starting.
            endpoints.GetStatus("bind-broken").Should().BeNull();
            endpoints.Statuses.Should().BeEmpty();
            endpoints.EndpointNames.Should().BeEmpty();
        }
        finally {
            await ((IHostedService)endpoints).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Dialer_ConnectsAuthenticatesAndReconnectsAfterPeerDrop() {
        var ct = TestContext.Current.CancellationToken;
        var device = new TcpListener(IPAddress.Loopback, 0);
        device.Start();
        var port = ((IPEndPoint)device.LocalEndpoint).Port;

        var observer = new AwaitableConnectionObserver();
        var inbound = Channel.CreateUnbounded<string>();
        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddSingleton(observer);
        services.AddSingleton<IClientConnectionObserver>(sp => sp.GetRequiredService<AwaitableConnectionObserver>());
        services.AddSingleton(new DialerHandler(inbound.Writer));
        services.AddElarionTcpConnectionDialer<DialerHandler>(o => {
            o.Host = "127.0.0.1";
            o.Port = port;
            o.Framer = new DelimitedTcpFramer((byte)'\n');
            o.ReconnectMinDelay = TimeSpan.FromMilliseconds(50);
            o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(200);
        });
        var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(ct);

        try {
            // First session: the dialer initiates, the handler introduces itself, the device tickets it.
            using (var session = await device.AcceptTcpClientAsync(ct)) {
                var stream = session.GetStream();
                (await ReadLineAsync(stream, ct)).Should().Be("hello");
                await WriteLineAsync(stream, "ticket:dev-9", ct);
                (await observer.Connected.Task.WaitAsync(ct)).Connection.PrincipalId.Should().Be("dev-9");

                await WriteLineAsync(stream, "reading:42", ct);
                (await inbound.Reader.ReadAsync(ct)).Should().Be("reading:42");
            }

            // The device dropped the link: the dialer unregisters and redials with backoff.
            await observer.Disconnected.Task.WaitAsync(ct);
            observer.Reset();
            using var second = await device.AcceptTcpClientAsync(ct);
            var secondStream = second.GetStream();
            (await ReadLineAsync(secondStream, ct)).Should().Be("hello");
            await WriteLineAsync(secondStream, "ticket:dev-9", ct);
            (await observer.Connected.Task.WaitAsync(ct)).Connection.PrincipalId.Should().Be("dev-9");
        }
        finally {
            foreach (var service in hosted) await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
            device.Stop();
        }
    }

    [Fact]
    public async Task DynamicEndpoints_ReconfigureReconnectsUnderNewSettings_AndRemoveTearsDown() {
        var ct = TestContext.Current.CancellationToken;
        using var deviceA = new TcpListener(IPAddress.Loopback, 0);
        using var deviceB = new TcpListener(IPAddress.Loopback, 0);
        deviceA.Start();
        deviceB.Start();

        var observer = new AwaitableConnectionObserver();
        var inbound = Channel.CreateUnbounded<string>();
        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddElarionTcpConnectionEndpoints();
        services.AddSingleton(observer);
        services.AddSingleton<IClientConnectionObserver>(sp => sp.GetRequiredService<AwaitableConnectionObserver>());
        services.AddSingleton(new DialerHandler(inbound.Writer));
        await using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<TcpConnectionEndpoints>();

        try {
            // The binding starts as a dialer at device A.
            await endpoints.ApplyDialerAsync<DialerHandler>("bind-1", o => {
                o.Host = "127.0.0.1";
                o.Port = ((IPEndPoint)deviceA.LocalEndpoint).Port;
                o.Framer = new DelimitedTcpFramer((byte)'\n');
                o.ReconnectMinDelay = TimeSpan.FromMilliseconds(50);
            }, ct);
            using (var session = await deviceA.AcceptTcpClientAsync(ct)) {
                var stream = session.GetStream();
                (await ReadLineAsync(stream, ct)).Should().Be("hello");
                await WriteLineAsync(stream, "ticket:dev-A", ct);
                (await observer.Connected.Task.WaitAsync(ct)).Connection.PrincipalId.Should().Be("dev-A");
                observer.Reset();

                // Re-applying the same binding with new settings reconnects it: the device-A link drops
                // while the session is still open, then the dialer establishes at device B.
                await endpoints.ApplyDialerAsync<DialerHandler>("bind-1", o => {
                    o.Host = "127.0.0.1";
                    o.Port = ((IPEndPoint)deviceB.LocalEndpoint).Port;
                    o.Framer = new DelimitedTcpFramer((byte)'\n');
                    o.ReconnectMinDelay = TimeSpan.FromMilliseconds(50);
                }, ct);
                await observer.Disconnected.Task.WaitAsync(ct);
            }

            using var sessionB = await deviceB.AcceptTcpClientAsync(ct);
            var streamB = sessionB.GetStream();
            (await ReadLineAsync(streamB, ct)).Should().Be("hello");
            await WriteLineAsync(streamB, "ticket:dev-B", ct);
            (await observer.Connected.Task.WaitAsync(ct)).Connection.PrincipalId.Should().Be("dev-B");
            endpoints.EndpointNames.Should().BeEquivalentTo(["bind-1"]);

            observer.Reset();
            (await endpoints.RemoveAsync("bind-1", ct)).Should().BeTrue();
            await observer.Disconnected.Task.WaitAsync(ct);
            endpoints.EndpointNames.Should().BeEmpty();
            (await endpoints.RemoveAsync("bind-1", ct)).Should().BeFalse();
        }
        finally {
            await ((IHostedService)endpoints).StopAsync(CancellationToken.None);
            deviceA.Stop();
            deviceB.Stop();
        }
    }

    [Fact]
    public async Task DynamicEndpoints_AdvertiseBindingHealthWithReasons() {
        var ct = TestContext.Current.CancellationToken;
        // Occupy a port so the second binding's listen fails.
        using var occupant = new TcpListener(IPAddress.Loopback, 0);
        occupant.Start();
        var occupiedPort = ((IPEndPoint)occupant.LocalEndpoint).Port;

        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddElarionTcpConnectionEndpoints();
        services.AddSingleton<ChallengeTcpHandler>();
        services.AddSingleton(new DialerHandler(Channel.CreateUnbounded<string>().Writer));
        await using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<TcpConnectionEndpoints>();

        var transitions = Channel.CreateUnbounded<TcpEndpointStatus>();
        endpoints.StatusChanged += status => transitions.Writer.TryWrite(status);

        try {
            // A healthy listener advertises Listening.
            await endpoints.ApplyListenerAsync<ChallengeTcpHandler>("bind-ok", o => {
                o.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                o.Framer = new DelimitedTcpFramer((byte)'\n');
            }, ct);
            var listening = await transitions.Reader.ReadAsync(ct);
            listening.Should().BeEquivalentTo(
                new { Name = "bind-ok", Mode = TcpEndpointMode.Listener, State = TcpEndpointState.Listening });
            endpoints.GetStatus("bind-ok")!.State.Should().Be(TcpEndpointState.Listening);

            // A binding whose port is taken advertises Faulted with the reason — visible, not just logged.
            await endpoints.ApplyListenerAsync<ChallengeTcpHandler>("bind-taken", o => {
                o.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, occupiedPort);
                o.Framer = new DelimitedTcpFramer((byte)'\n');
            }, ct);
            var faulted = await transitions.Reader.ReadAsync(ct);
            faulted.Name.Should().Be("bind-taken");
            faulted.State.Should().Be(TcpEndpointState.Faulted);
            faulted.Error.Should().NotBeNullOrEmpty();
            endpoints.Statuses.Should().HaveCount(2);

            // A dialer whose device is unreachable advertises Dialing with the last attempt's failure.
            occupant.Stop();
            await endpoints.ApplyDialerAsync<DialerHandler>("bind-unreachable", o => {
                o.Host = "127.0.0.1";
                o.Port = occupiedPort; // nothing listens here anymore
                o.Framer = new DelimitedTcpFramer((byte)'\n');
                o.ReconnectMinDelay = TimeSpan.FromMilliseconds(20);
            }, ct);
            var dialing = await transitions.Reader.ReadAsync(ct);
            dialing.Name.Should().Be("bind-unreachable");
            dialing.State.Should().Be(TcpEndpointState.Dialing);
            dialing.Error.Should().NotBeNullOrEmpty();
        }
        finally {
            await ((IHostedService)endpoints).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DynamicEndpoints_FlipDirectionFromListenerToDialer() {
        var ct = TestContext.Current.CancellationToken;
        using var device = new TcpListener(IPAddress.Loopback, 0);
        device.Start();

        var observer = new AwaitableConnectionObserver();
        var boundEndPoint = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddElarionTcpConnectionEndpoints();
        services.AddSingleton(observer);
        services.AddSingleton<IClientConnectionObserver>(sp => sp.GetRequiredService<AwaitableConnectionObserver>());
        services.AddSingleton<ChallengeTcpHandler>();
        services.AddSingleton(new DialerHandler(Channel.CreateUnbounded<string>().Writer));
        await using var provider = services.BuildServiceProvider();
        var endpoints = provider.GetRequiredService<TcpConnectionEndpoints>();

        try {
            // The binding starts as a server-based endpoint: a device dials in.
            await endpoints.ApplyListenerAsync<ChallengeTcpHandler>("bind-flip", o => {
                o.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                o.Framer = new DelimitedTcpFramer((byte)'\n');
                o.OnListening = boundEndPoint.SetResult;
            }, ct);
            var listenPort = await boundEndPoint.Task.WaitAsync(ct);
            using (var inDialing = new TcpClient()) {
                await inDialing.ConnectAsync(listenPort, ct);
                var stream = inDialing.GetStream();
                (await ReadLineAsync(stream, ct)).Should().Be("challenge");
                await WriteLineAsync(stream, "device:flip-1", ct);
                (await ReadLineAsync(stream, ct)).Should().Be("welcome");
                await observer.Connected.Task.WaitAsync(ct);
                observer.Reset();

                // Same binding, flipped to client-based: the listener (and its connection) goes down and
                // the endpoint now dials the device instead.
                await endpoints.ApplyDialerAsync<DialerHandler>("bind-flip", o => {
                    o.Host = "127.0.0.1";
                    o.Port = ((IPEndPoint)device.LocalEndpoint).Port;
                    o.Framer = new DelimitedTcpFramer((byte)'\n');
                    o.ReconnectMinDelay = TimeSpan.FromMilliseconds(50);
                }, ct);
                await observer.Disconnected.Task.WaitAsync(ct);
            }

            using var session = await device.AcceptTcpClientAsync(ct);
            var deviceStream = session.GetStream();
            (await ReadLineAsync(deviceStream, ct)).Should().Be("hello");
            await WriteLineAsync(deviceStream, "ticket:flip-1", ct);
            (await observer.Connected.Task.WaitAsync(ct)).Connection.PrincipalId.Should().Be("flip-1");

            // The old listening socket is gone: a fresh connect to it must fail.
            using var probe = new TcpClient();
            var reconnect = async () =>
                await probe.ConnectAsync(listenPort, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
            await reconnect.Should().ThrowAsync<Exception>();
        }
        finally {
            await ((IHostedService)endpoints).StopAsync(CancellationToken.None);
            device.Stop();
        }
    }

    [Fact]
    public async Task Runner_InvalidPerConnectionOverride_IsRejectedBeforeAuthenticationOrRegistration() {
        var handler = new InvalidOverrideTcpHandler();
        await using var stream = new ChunkedReadStream();
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var options = new ElarionTcpConnectionOptions { Framer = new DelimitedTcpFramer((byte)'\n') };

        await TcpConnectionRunner.RunAsync(
            stream, new TcpConnectionPeer(null, null), stream, null, options, handler, registry,
            null, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TestContext.Current.CancellationToken);

        handler.AuthenticateCalls.Should().Be(0);
        registry.Connections.Should().BeEmpty();
        stream.ReadRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Runner_RegistrationFailure_DoesNotUnregisterAnotherSink_AndFailsLoud() {
        var existing = new SimulatedClientConnection("existing", connectionId: "existing");
        var registry = new RejectingRegistrationRegistry(existing);
        await using var stream = new ChunkedReadStream();
        var options = new ElarionTcpConnectionOptions { Framer = new DelimitedTcpFramer((byte)'\n') };
        var logger = new CollectingLogger();

        await TcpConnectionRunner.RunAsync(
            stream, new TcpConnectionPeer(null, null), stream, null, options,
            new RegistrationFailureTcpHandler(), registry, null, TimeProvider.System,
            logger, TestContext.Current.CancellationToken);

        registry.UnregisterCalls.Should().Be(0);
        registry.Existing.Should().BeSameAs(existing);
        // A rejected registration is an adapter bug and must surface loudly — error level, saying
        // "rejected by the registry", not the generic codec-failure warning.
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Error);
        entry.Message.Should().Contain("rejected by the registry");
    }

    private sealed class CollectingLogger : Microsoft.Extensions.Logging.ILogger {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task Runner_OversizedFramedAuthentication_IsRejectedBeforeRegistration() {
        var handler = new AuthenticationRecordingTcpHandler();
        var writer = new ArrayBufferWriter<byte>();
        new LengthPrefixedTcpFramer().WriteMessage([1, 2, 3, 4], writer);
        await using var stream = new ChunkedReadStream(writer.WrittenMemory.ToArray());
        await using var provider = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var options = new ElarionTcpConnectionOptions {
            Framer = new LengthPrefixedTcpFramer(), MaxInboundFrameBytes = 7, InitialReadBufferBytes = 3
        };

        await TcpConnectionRunner.RunAsync(
            stream, new TcpConnectionPeer(null, null), stream, null, options, handler, registry,
            null, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            TestContext.Current.CancellationToken);

        handler.AuthenticateCalls.Should().Be(1);
        registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task ClientConnection_MaliciousFramerCannotAllocatePastOutboundLimit() {
        await using var stream = new RecordingWriteStream();
        var (connection, _) = CreateStandaloneConnection(
            stream, new GreedyTcpFramer(), 4, 8);

        var send = async () => await connection.SendBinaryAsync(
            new byte[] { 1 }, TestContext.Current.CancellationToken);

        await send.Should().ThrowAsync<TcpOutboundFrameTooLargeException>();
        stream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task ClientConnection_OutboundExactLimitWrites_AndOneByteOverDoesNotWrite() {
        await using var stream = new RecordingWriteStream();
        var (connection, _) = CreateStandaloneConnection(
            stream, new LengthPrefixedTcpFramer(), 4, 8);

        await connection.SendBinaryAsync(new byte[] { 1, 2, 3, 4 }, TestContext.Current.CancellationToken);
        stream.Writes.Should().ContainSingle().Which.Should().HaveCount(8);

        var oversized = async () => await connection.SendBinaryAsync(
            new byte[] { 1, 2, 3, 4, 5 }, TestContext.Current.CancellationToken);
        await oversized.Should().ThrowAsync<TcpOutboundFrameTooLargeException>();
        stream.Writes.Should().ContainSingle();
    }

    [Fact]
    public async Task WriterSend_CompleteMessage_TransformsThePayloadInPlaceOnTheWire() {
        await using var stream = new RecordingWriteStream();
        var framer = new ScramblingTcpFramer();
        framer.EnableScrambling();
        var (connection, _) = CreateStandaloneConnection(stream, framer, 16, 64);

        // The writer-send serializes the plaintext straight into the frame buffer; CompleteMessage's
        // writable payload lets the framer transform those bytes before the physical write — the seam an
        // encrypting framer needs, since the plaintext already occupies the frame's payload region.
        await connection.SendBinaryAsync("ping", static (payload, writer) =>
            writer.Write(Encoding.UTF8.GetBytes(payload)), TestContext.Current.CancellationToken);

        stream.Writes.Should().ContainSingle().Which.Should().Equal(Scramble("ping"));
    }

    /// <summary>A sink over a bare stream — the writer/lifetime wiring the runner normally performs,
    /// for tests that exercise the outbound path without a full connection lifecycle.</summary>
    internal static (TcpClientConnection Connection, TcpConnectionLifetime Lifetime) CreateStandaloneConnection(
        Stream stream, TcpMessageFramer framer, int initialSendBufferBytes, int maxOutboundMessageBytes,
        int maxPendingSends = 8, TimeSpan? sendTimeout = null, TimeProvider? timeProvider = null) {
        var identity = new ClientConnection {
            ConnectionId = "standalone",
            Transport = "test",
            Principal = new ClaimsPrincipal(new ClaimsIdentity()),
            ConnectedAt = DateTimeOffset.UtcNow
        };
        var lifetime = new TcpConnectionLifetime(stream, TimeSpan.FromSeconds(5), TimeProvider.System);
        var writer = new TcpOutboundWriter(
            stream, framer, initialSendBufferBytes, maxOutboundMessageBytes, maxPendingSends,
            identity.ConnectionId, identity.Transport, lifetime, sendTimeout ?? Timeout.InfiniteTimeSpan,
            timeProvider ?? TimeProvider.System);
        lifetime.AttachWriter(writer);
        return (new TcpClientConnection(identity, writer, lifetime, null, timeProvider ?? TimeProvider.System), lifetime);
    }

    private static Task<TcpTestHost> StartListenerHostAsync(CancellationToken ct, TimeSpan? idleTimeout = null) {
        return StartListenerHostAsync<ChallengeTcpHandler>(ct, idleTimeout);
    }

    private static async Task<TcpTestHost> StartListenerHostAsync<THandler>(
        CancellationToken ct, TimeSpan? idleTimeout = null, Action<ElarionTcpListenerOptions>? configure = null)
        where THandler : TcpConnectionHandler, new() {
        var boundEndPoint = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddElarionConnections();
        services.AddSingleton<THandler>();
        services.AddSingleton<AwaitableConnectionObserver>();
        services.AddSingleton<IClientConnectionObserver>(sp => sp.GetRequiredService<AwaitableConnectionObserver>());
        services.AddElarionTcpConnectionListener<THandler>(o => {
            o.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            o.Framer = new DelimitedTcpFramer((byte)'\n');
            o.IdleTimeout = idleTimeout;
            o.OnListening = boundEndPoint.SetResult;
            configure?.Invoke(o);
        });
        var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) await service.StartAsync(ct);

        return new TcpTestHost(provider, hosted, await boundEndPoint.Task.WaitAsync(ct));
    }

    private static async Task WriteLineAsync(NetworkStream stream, string line, CancellationToken ct) {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct);
    }

    private static Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken ct) {
        return ReadUntilAsync(stream, (byte)'\n', ct);
    }

    private static async Task<string?> ReadUntilAsync(NetworkStream stream, byte delimiter, CancellationToken ct) {
        var raw = await ReadRawUntilAsync(stream, delimiter, ct);
        return raw is null ? null : Encoding.UTF8.GetString(raw);
    }

    private static async Task<byte[]?> ReadRawUntilAsync(NetworkStream stream, byte delimiter, CancellationToken ct) {
        var buffer = new List<byte>();
        var single = new byte[1];
        while (true) {
            var read = await stream.ReadAsync(single.AsMemory(), ct);
            if (read == 0) return null;

            if (single[0] == delimiter) return buffer.ToArray();

            buffer.Add(single[0]);
        }
    }

    /// <summary>The client-side mirror of <see cref="ScramblingTcpFramer"/>: payload bytes transformed,
    /// delimiter structural (clear).</summary>
    private static byte[] Scramble(string payload) {
        var bytes = Encoding.UTF8.GetBytes(payload + "\n");
        for (var i = 0; i < bytes.Length - 1; i++) bytes[i] ^= ScramblingTcpFramer.Key;
        return bytes;
    }

    private static string Descramble(byte[] payload) {
        for (var i = 0; i < payload.Length; i++) payload[i] ^= ScramblingTcpFramer.Key;
        return Encoding.UTF8.GetString(payload);
    }

    private sealed class TcpTestHost(
        ServiceProvider provider,
        IReadOnlyList<IHostedService> hosted,
        IPEndPoint endPoint) : IAsyncDisposable {
        public IClientConnectionRegistry Registry => provider.GetRequiredService<IClientConnectionRegistry>();

        public AwaitableConnectionObserver Observer => provider.GetRequiredService<AwaitableConnectionObserver>();

        public THandler Handler<THandler>() where THandler : TcpConnectionHandler {
            return provider.GetRequiredService<THandler>();
        }

        public async Task<TcpClient> ConnectAsync(CancellationToken ct) {
            var client = new TcpClient();
            await client.ConnectAsync(endPoint, ct);
            return client;
        }

        public async ValueTask DisposeAsync() {
            foreach (var service in hosted) await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    /// <summary>Listener-side: in-socket challenge/response + an echo codec with an idle keepalive.</summary>
    private sealed class ChallengeTcpHandler : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new ChallengeSession());
        }
    }

    /// <summary>The shared challenge/response session: authenticates a "device:" reply and defaults to the
    /// echo codec; stateful handlers derive and override what differs.</summary>
    private class ChallengeSession(TcpConnectionSettings? settings = null) : TcpConnectionSession {
        public override TcpConnectionSettings? Settings => settings;

        public override async ValueTask<ClientConnectionTicket?> AuthenticateAsync(
            TcpHandshakeContext handshake, CancellationToken ct) {
            await handshake.SendTextAsync("challenge", ct);
            var reply = await handshake.ReceiveTextAsync(ct);
            if (reply is null || !reply.StartsWith("device:", StringComparison.Ordinal)) return null;

            await handshake.SendTextAsync("welcome", ct);
            return new ClientConnectionTicket {
                Principal = new ClaimsPrincipal(new ClaimsIdentity("device")),
                PrincipalId = reply["device:".Length..]
            };
        }

        public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
            return new EchoTcpProtocol(connection);
        }
    }

    private sealed class EchoTcpProtocol(TcpClientConnection connection) : IClientConnectionProtocol {
        // Bytes are bytes on TCP: text protocols decode in the codec — the one-liner the framer no longer does.
        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return connection.SendTextAsync("echo:" + Encoding.UTF8.GetString(message.Span), ct);
        }

        public ValueTask OnIdleAsync(CancellationToken ct) {
            return connection.SendTextAsync("idle-poll", ct);
        }
    }

    /// <summary>One endpoint, two wire framings: the first connection keeps the endpoint defaults, every
    /// later one is switched to '|' delimiters via per-connection settings. The cross-connection counter
    /// legitimately lives on the handler; everything per-connection lives on the session.</summary>
    private sealed class MultiFramingHandler : TcpConnectionHandler {
        private int _connections;

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            var settings = Interlocked.Increment(ref _connections) == 1
                ? new TcpConnectionSettings { Transport = "tcp-lines" }
                : new TcpConnectionSettings {
                    Framer = new DelimitedTcpFramer((byte)'|'),
                    Transport = "tcp-pipes"
                };
            return ValueTask.FromResult<TcpConnectionSession?>(new ChallengeSession(settings));
        }
    }

    /// <summary>The encryption-toggle shape: the session creates its stateful framer, returns it through
    /// <c>Settings</c>, and hands it typed to the codec — per-connection state as session fields, no
    /// downcasts and no correlation lookups.</summary>
    private sealed class NegotiatedScramblingHandler : TcpConnectionHandler {
        public ModeSwitchingEchoProtocol? Protocol { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new NegotiatedScramblingSession(this));
        }

        private sealed class NegotiatedScramblingSession(NegotiatedScramblingHandler handler) : ChallengeSession {
            private readonly ScramblingTcpFramer _framer = new();

            public override TcpConnectionSettings? Settings => new() { Framer = _framer };

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return handler.Protocol = new ModeSwitchingEchoProtocol(connection, _framer);
            }
        }
    }

    private sealed class ModeSwitchingEchoProtocol(TcpClientConnection connection, ScramblingTcpFramer framer)
        : IClientConnectionProtocol {
        public TaskCompletionSource<ClientConnectionEnd> Closed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnClosedAsync(ClientConnection closed, ClientConnectionEnd end, CancellationToken ct) {
            Closed.TrySetResult(end);
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            var text = Encoding.UTF8.GetString(message.Span);
            if (text == "go-secure") {
                // Await the plaintext acknowledgement first — a completed send means the frame was
                // physically written, so the flip lands exactly between "ok" and the next outbound frame.
                await connection.SendTextAsync("ok", ct);
                framer.EnableScrambling();
                return;
            }

            await connection.SendTextAsync("echo:" + text, ct);
        }
    }

    /// <summary>Line framing plus a negotiable same-length payload transform (XOR) — the minimal stand-in
    /// for a framer that switches into encrypted framing after a key exchange. The delimiter stays
    /// structural (clear); only payload bytes are transformed.</summary>
    private sealed class ScramblingTcpFramer : TcpMessageFramer {
        public const byte Key = 0x2A;
        private volatile bool _scramble;

        public void EnableScrambling() {
            _scramble = true;
        }

        public override bool TryReadMessage(ReadOnlyMemory<byte> buffer, out int consumed,
            out ReadOnlyMemory<byte> message) {
            consumed = 0;
            message = default;
            var index = buffer.Span.IndexOf((byte)'\n');
            if (index < 0) return false;

            consumed = index + 1;
            if (!_scramble) {
                message = buffer[..index];
                return true;
            }

            var payload = buffer[..index].ToArray();
            for (var i = 0; i < payload.Length; i++) payload[i] ^= Key;
            message = payload;
            return true;
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            return 0;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload, IBufferWriter<byte> output) {
            // The writable payload is the point: the caller serialized plaintext in place, and the framer
            // transforms exactly those bytes before the physical write.
            if (_scramble)
                for (var i = 0; i < payload.Length; i++) payload[i] ^= Key;

            var tail = output.GetSpan(1);
            tail[0] = (byte)'\n';
            output.Advance(1);
        }
    }

    /// <summary>Dialer-side: introduces itself and expects a ticket line from the device.</summary>
    private sealed class DialerHandler(ChannelWriter<string> inbound) : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new DialerSession(inbound));
        }

        private sealed class DialerSession(ChannelWriter<string> inbound) : TcpConnectionSession {
            public override async ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                TcpHandshakeContext handshake, CancellationToken ct) {
                await handshake.SendTextAsync("hello", ct);
                var reply = await handshake.ReceiveTextAsync(ct);
                if (reply is null || !reply.StartsWith("ticket:", StringComparison.Ordinal)) return null;

                return new ClientConnectionTicket {
                    Principal = new ClaimsPrincipal(new ClaimsIdentity("device")),
                    PrincipalId = reply["ticket:".Length..]
                };
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new RecordingTcpProtocol(inbound);
            }
        }
    }

    private sealed class RecordingTcpProtocol(ChannelWriter<string> inbound) : IClientConnectionProtocol {
        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return inbound.WriteAsync(Encoding.UTF8.GetString(message.Span), ct);
        }
    }

    /// <summary>Records the codec teardown signal; optionally fails on a message (to provoke a codec-fault
    /// close) and from <c>OnClosedAsync</c> itself (to prove teardown is failure-isolated).</summary>
    private sealed class ClosureRecordingHandler(bool throwOnMessage = false, bool throwOnClosed = false)
        : TcpConnectionHandler {
        public ClosureRecordingProtocol? Protocol { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(
                new ClosureRecordingSession(this, throwOnMessage, throwOnClosed));
        }

        private sealed class ClosureRecordingSession(
            ClosureRecordingHandler handler, bool throwOnMessage, bool throwOnClosed) : ChallengeSession {
            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return handler.Protocol = new ClosureRecordingProtocol(throwOnMessage, throwOnClosed);
            }
        }
    }

    private sealed class ClosureRecordingProtocol(bool throwOnMessage, bool throwOnClosed)
        : IClientConnectionProtocol {
        public TaskCompletionSource<(ClientConnection Connection, ClientConnectionEnd End)> Closed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return throwOnMessage
                ? throw new InvalidOperationException("codec parse failure")
                : ValueTask.CompletedTask;
        }

        public ValueTask OnClosedAsync(ClientConnection connection, ClientConnectionEnd end, CancellationToken ct) {
            Closed.TrySetResult((connection, end));
            if (throwOnClosed) throw new InvalidOperationException("teardown failure");

            return ValueTask.CompletedTask;
        }
    }

    private sealed class OpeningFailureTcpHandler : TcpConnectionHandler {
        public OpeningFailureTcpProtocol? Protocol { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new OpeningFailureSession(this));
        }

        private sealed class OpeningFailureSession(OpeningFailureTcpHandler handler) : ChallengeSession {
            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return handler.Protocol = new OpeningFailureTcpProtocol();
            }
        }
    }

    private sealed class OpeningFailureTcpProtocol : IClientConnectionProtocol {
        public int Opened { get; private set; }
        public int Messages { get; private set; }

        public ValueTask OnOpenedAsync(ClientConnection connection, CancellationToken ct) {
            Opened++;
            throw new InvalidOperationException("required setup failed");
        }

        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            Messages++;
            return ValueTask.CompletedTask;
        }
    }


    public enum FramerViolation {
        /// <summary>Not a violation: a framer-owned message buffer (the transforming-framer shape).</summary>
        None,
        NegativeConsumed,
        ConsumedPastAvailable,
        ZeroConsumedComplete,
        MessageBeyondConsumed
    }

    private sealed class VariableHeaderTcpFramer : TcpMessageFramer {
        public override bool TryReadMessage(ReadOnlyMemory<byte> buffer, out int consumed,
            out ReadOnlyMemory<byte> message) {
            consumed = 0;
            message = default;
            if (buffer.IsEmpty) return false;

            var headerLength = buffer.Span[0];
            if (headerLength < 2 || buffer.Length < headerLength) return false;

            var payloadLength = buffer.Span[headerLength - 1];
            if (buffer.Length < headerLength + payloadLength) return false;

            consumed = headerLength + payloadLength;
            message = buffer.Slice(headerLength, payloadLength);
            return true;
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            const byte headerLength = 5;
            var header = output.GetSpan(headerLength);
            header[..headerLength].Clear();
            header[0] = headerLength;
            output.Advance(headerLength);
            return headerLength;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload,
            IBufferWriter<byte> output) {
            if (payload.Length > byte.MaxValue) throw new ArgumentOutOfRangeException(nameof(payload));

            prologue[4] = (byte)payload.Length;
        }
    }

    private sealed class GreedyTcpFramer : TcpMessageFramer {
        public override bool TryReadMessage(
            ReadOnlyMemory<byte> buffer,
            out int consumed,
            out ReadOnlyMemory<byte> message) {
            consumed = 0;
            message = default;
            return false;
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            output.GetSpan(1024 * 1024);
            return 0;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload,
            IBufferWriter<byte> output) {
        }
    }

    private sealed class CompleteFrameFramer : TcpMessageFramer {
        public override bool TryReadMessage(ReadOnlyMemory<byte> buffer, out int consumed,
            out ReadOnlyMemory<byte> message) {
            // Completes only once the whole 5-byte frame arrived; incomplete bytes stay buffered (not
            // noise), so an oversized frame accumulates against the reader's cap.
            var complete = buffer.Length == 5;
            consumed = complete ? buffer.Length : 0;
            message = complete ? buffer : default;
            return complete;
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            return 0;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload,
            IBufferWriter<byte> output) {
        }
    }

    private sealed class NeverCompleteFramer : TcpMessageFramer {
        public override bool TryReadMessage(ReadOnlyMemory<byte> buffer, out int consumed,
            out ReadOnlyMemory<byte> message) {
            consumed = 0;
            message = default;
            return false;
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            return 0;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload,
            IBufferWriter<byte> output) {
        }
    }

    private sealed class MalformedTcpFramer(FramerViolation violation) : TcpMessageFramer {
        public override bool TryReadMessage(ReadOnlyMemory<byte> buffer, out int consumed,
            out ReadOnlyMemory<byte> message) {
            var foreign = new byte[] { 9 };
            switch (violation) {
                case FramerViolation.NegativeConsumed:
                    consumed = -1;
                    message = default;
                    return false;
                case FramerViolation.ConsumedPastAvailable:
                    consumed = buffer.Length + 1;
                    message = default;
                    return false;
                case FramerViolation.ZeroConsumedComplete:
                    consumed = 0;
                    message = default;
                    return true;
                case FramerViolation.None:
                    consumed = 1;
                    message = foreign;
                    return true;
                case FramerViolation.MessageBeyondConsumed:
                    consumed = 1;
                    message = buffer.Slice(1, 1);
                    return true;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public override int BeginMessage(IBufferWriter<byte> output) {
            return 0;
        }

        public override void CompleteMessage(Span<byte> prologue, Span<byte> payload,
            IBufferWriter<byte> output) {
        }
    }

    private class ChunkedReadStream(params byte[][] chunks) : Stream {
        private readonly Queue<byte[]> _chunks = new(chunks);
        private int _offset;

        public List<int> ReadRequests { get; } = [];
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
            ReadRequests.Add(buffer.Length);
            while (_chunks.TryPeek(out var chunk)) {
                var count = Math.Min(buffer.Length, chunk.Length - _offset);
                chunk.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                if (_offset == chunk.Length) {
                    _chunks.Dequeue();
                    _offset = 0;
                }

                return ValueTask.FromResult(count);
            }

            return ValueTask.FromResult(0);
        }

        public override int Read(byte[] buffer, int offset, int count) {
            return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override void Flush() {
        }

        public override long Seek(long offset, SeekOrigin origin) {
            throw new NotSupportedException();
        }

        public override void SetLength(long value) {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }
    }

    private sealed class RecordingReadStream(params byte[] bytes) : ChunkedReadStream(bytes);

    private sealed class RecordingWriteStream : Stream {
        public List<byte[]> Writes { get; } = [];
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) {
            Writes.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override void Flush() {
        }

        public override int Read(byte[] buffer, int offset, int count) {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) {
            throw new NotSupportedException();
        }

        public override void SetLength(long value) {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) {
            Writes.Add(buffer.AsSpan(offset, count).ToArray());
        }
    }

    private sealed class InvalidOverrideTcpHandler : TcpConnectionHandler {
        public int AuthenticateCalls { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new InvalidOverrideSession(this));
        }

        private sealed class InvalidOverrideSession(InvalidOverrideTcpHandler handler) : TcpConnectionSession {
            public override TcpConnectionSettings? Settings => new() { MaxInboundFrameBytes = 0 };

            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(TcpHandshakeContext handshake,
                CancellationToken ct) {
                handler.AuthenticateCalls++;
                return ValueTask.FromResult<ClientConnectionTicket?>(null);
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                throw new NotSupportedException();
            }
        }
    }

    private sealed class RegistrationFailureTcpHandler : TcpConnectionHandler {
        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new RegistrationFailureSession());
        }

        private sealed class RegistrationFailureSession : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
                TcpHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                    Principal = new ClaimsPrincipal(new ClaimsIdentity())
                });
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new NoOpTcpProtocol();
            }
        }
    }

    private sealed class RejectingRegistrationRegistry(IClientConnectionSink existing) : IClientConnectionRegistry {
        public IClientConnectionSink Existing { get; } = existing;
        public int UnregisterCalls { get; private set; }
        public IReadOnlyCollection<IClientConnectionSink> Connections => [Existing];

        public ValueTask RegisterAsync(
            IClientConnectionSink connection, ClientConnectionRegistration registration,
            CancellationToken ct = default) {
            throw new InvalidOperationException("duplicate connection id");
        }

        public ValueTask UnregisterAsync(string connectionId, ClientConnectionEnd end,
            CancellationToken ct = default) {
            UnregisterCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<ClientConnectionPromotionStatus> PromoteAsync(
            string connectionId,
            ClientConnectionIdentity identity,
            CancellationToken ct = default) {
            return ValueTask.FromResult(ClientConnectionPromotionStatus.ConnectionNotFound);
        }

        public bool TryGet(
            string connectionId,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)]
            out IClientConnectionSink? connection) {
            connection = Existing;
            return true;
        }

        public IReadOnlyList<IClientConnectionSink> GetForPrincipal(string principalId) {
            return [Existing];
        }
    }

    private sealed class NoOpTcpProtocol : IClientConnectionProtocol {
        public ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AuthenticationRecordingTcpHandler : TcpConnectionHandler {
        public int AuthenticateCalls { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(
            TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new AuthenticationRecordingSession(this));
        }

        private sealed class AuthenticationRecordingSession(AuthenticationRecordingTcpHandler handler)
            : TcpConnectionSession {
            public override async ValueTask<ClientConnectionTicket?> AuthenticateAsync(TcpHandshakeContext handshake,
                CancellationToken ct) {
                handler.AuthenticateCalls++;
                await handshake.ReceiveAsync(ct);
                return null;
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                throw new NotSupportedException();
            }
        }
    }
}
