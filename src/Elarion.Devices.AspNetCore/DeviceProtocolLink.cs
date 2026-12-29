using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.DeviceProtocol;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.AspNetCore;

/// <summary>Admits signed-in devices to the device link (spec 0121, FR-024, FR-025).</summary>
internal sealed class DeviceLinkHandler(
    DeviceProtocolAuthentication authentication,
    DeviceProtocolDispatcher dispatcher,
    IDeviceLinks links,
    TimeProvider time,
    IElarionJsonSerialization json,
    IServiceScopeFactory scopeFactory) : WebSocketConnectionHandler {
    /// <inheritdoc />
    public override async ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(HttpContext context, CancellationToken ct) {
        var caller = await authentication.SignInAsync(context, ct).ConfigureAwait(false);
        if (caller.Device is not { } device || caller.Principal is not { } principal)
            return WebSocketConnectionAdmission.Refuse(caller.Status, caller.RetryAfter);

        var options = context.GetEndpoint()!.Metadata.GetRequiredMetadata<ElarionDeviceProtocolOptions>();
        return new Session(principal, device, connection =>
            new DeviceProtocolLink(connection, device, options, dispatcher, links, time, json, scopeFactory));
    }

    private sealed class Session(ClaimsPrincipal principal, DeviceIdentity device,
        Func<WebSocketClientConnection, DeviceProtocolLink> create) : WebSocketConnectionSession {
        public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(WebSocketHandshakeContext handshake,
            CancellationToken ct) {
            return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                Principal = principal, PrincipalId = device.Id
            });
        }

        public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
            return create(connection);
        }
    }
}

/// <summary>
/// One device link: it answers the device's messages in their order, and sends what is open once the device said hello
/// (FR-029, FR-032, FR-033). From then on it carries client calls as well.
/// </summary>
internal sealed class DeviceProtocolLink(
    WebSocketClientConnection connection,
    DeviceIdentity device,
    ElarionDeviceProtocolOptions options,
    DeviceProtocolDispatcher dispatcher,
    IDeviceLinks links,
    TimeProvider time,
    IElarionJsonSerialization json,
    IServiceScopeFactory scopeFactory) : IClientConnectionProtocol, IDeviceLinkTarget {
    private readonly DeviceLinkCalls _calls = new(json, connection.SendTextAsync);
    private DeviceAppliedMessage? _hello;
    private IDeviceLink? _link;

    /// <summary>Its number, which each report over it carries.</summary>
    public long Number => _link?.Number ?? 0;

    /// <summary>The hello was stored; what is open is sent after its answer.</summary>
    public void SaidHello(DeviceAppliedMessage configuration) {
        _hello = configuration;
    }

    /// <inheritdoc />
    public async ValueTask OnOpenedAsync(ClientConnection opened, CancellationToken ct) {
        _link = await links.OpenAsync(device, this, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask OnTextAsync(string message, CancellationToken ct) {
        var (request, refusal) = DeviceProtocolDispatcher.Read(Encoding.UTF8.GetBytes(message), _calls.TryTake);
        if (request is null) {
            if (refusal is not null) await SendAsync(DeviceProtocolDispatcher.Write(refusal), ct).ConfigureAwait(false);
            return;
        }

        var context = new DispatchScopeContext();
        var identity = connection.Connection;
        context.Set<ClaimsPrincipal>(identity.Principal);
        context.Set<ClientConnection>(identity);
        byte[]? answer;
        await using (var scope = scopeFactory.CreateAsyncScope()) {
            scope.ServiceProvider.SeedScope(context);
            answer = await dispatcher.DispatchAsync(request, scope.ServiceProvider, new DeviceProtocolCall(options, device, this), ct)
                .ConfigureAwait(false);
        }

        if (_hello is not { } hello) {
            if (answer is not null) await SendAsync(answer, ct).ConfigureAwait(false);
            return;
        }

        _hello = null;
        _calls.Open();
        try {
            if (answer is not null) await SendAsync(answer, ct).ConfigureAwait(false);
        }
        finally {
            _calls.Begin();
        }

        // A version that failed is tried again after a start: the device goes on from the one before it.
        _link!.Start(hello.Error is null ? hello.Version : null);
    }

    /// <inheritdoc />
    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(string name, TRequest request, ClientInvokeOptions? invokeOptions,
        CancellationToken ct) where TRequest : class {
        return _calls.CallAsync<TRequest, TResponse>(name, request, invokeOptions, ct);
    }

    /// <inheritdoc />
    public async ValueTask OnClosedAsync(ClientConnection closed, ClientConnectionEnd end, CancellationToken ct) {
        _calls.End(closed);
        if (_link is { } link) await link.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SendAsync(DeviceOpenWork work, CancellationToken cancellationToken) {
        if (DeviceProtocolDispatcher.ToMessage(work.Configuration) is { } configuration)
            await SendAsync(JsonSerializer.SerializeToUtf8Bytes(new DeviceNotification<DeviceConfigurationMessage> {
                Method = DeviceProtocolNames.Configure, Params = configuration
            }, DeviceProtocolJsonContext.Default.ConfigurationNotification), cancellationToken).ConfigureAwait(false);
        if (DeviceProtocolDispatcher.ToMessage(work.Command, time) is { } command)
            await SendAsync(JsonSerializer.SerializeToUtf8Bytes(new DeviceNotification<DeviceCommandMessage> {
                Method = DeviceProtocolNames.Command, Params = command
            }, DeviceProtocolJsonContext.Default.CommandNotification), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask ReplacedAsync(CancellationToken cancellationToken) {
        return connection.CloseAsync(ClientConnectionCloseReason.Replaced, cancellationToken);
    }

    private ValueTask SendAsync(byte[] message, CancellationToken cancellationToken) {
        return connection.SendTextAsync(Encoding.UTF8.GetString(message), cancellationToken);
    }
}
