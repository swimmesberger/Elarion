using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.ClientCommands;
using Elarion.DeviceProtocol;
using Elarion.JsonRpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.AspNetCore;

/// <summary>
/// The methods of the device protocol, and behind them the operations of the application that are available over connections
/// (spec 0121, FR-026 to FR-031), whichever way a message came. The protocol's own methods are no operations of the bus:
/// they have the names and the JSON firmware knows, whatever an application configures for its own.
/// </summary>
internal sealed class DeviceProtocolDispatcher {
    private static readonly HashSet<string> OwnMethods = new(StringComparer.Ordinal) {
        DeviceProtocolNames.Pair, DeviceProtocolNames.Hello, DeviceProtocolNames.Report, DeviceProtocolNames.ReplaceToken
    };

    /// <summary>The JSON of the protocol.</summary>
    public static readonly JsonSerializerOptions Json = CreateJson();

    // More than what an answer has around the content of a configuration and the arguments of a command.
    private const int AnswerRest = 1024;

    private readonly JsonRpcDispatcher _application;
    private readonly DeviceKinds _kinds;
    private readonly JsonRpcDispatcher _linkPairing;
    private readonly JsonRpcDispatcher _protocol;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;

    public DeviceProtocolDispatcher(OperationDispatcher operations, IElarionJsonSerialization json, DeviceKinds kinds,
        TimeProvider time, ILogger<JsonRpcDispatcher>? logger = null) {
        (_kinds, _time, _logger) = (kinds, time, logger);
        var application = new JsonSerializerOptions(json.Options);
        application.TypeInfoResolverChain.Insert(0, JsonRpcJsonContext.Default);
        // It has no method, and answers as for any other name that does not exist.
        _linkPairing = new JsonRpcDispatcher(new OperationDispatcher(), Json, logger).Freeze();
        _application = new JsonRpcDispatcher(operations, application, logger, OperationTransports.Connection);
        _protocol = new JsonRpcDispatcher(new OperationDispatcher(), Json, logger, OperationTransports.Connection)
            .MapDelegate<DevicePairMessage, DeviceCredentialAnswer>(DeviceProtocolNames.Pair, PairAsync)
            .MapDelegate<DeviceReportMessage, DeviceHelloAnswer>(DeviceProtocolNames.Hello, HelloAsync)
            .MapDelegate<DeviceReportMessage, DeviceReportAnswer>(DeviceProtocolNames.Report, ReportAsync)
            .MapDelegate<DeviceReplaceTokenMessage, DeviceCredentialAnswer>(DeviceProtocolNames.ReplaceToken, ReplaceTokenAsync)
            .Freeze();
    }

    /// <summary>
    /// Reads one message; the answer is the error of one that cannot be read, and then there is no request (FR-033). It is
    /// neither when <paramref name="tryTake"/> took the message.
    /// </summary>
    public static (JsonRpcRequest? Request, JsonRpcResponse? Refusal) Read(ReadOnlyMemory<byte> message,
        Func<JsonElement, bool>? tryTake = null) {
        try {
            using var document = JsonDocument.Parse(message);
            // A batch too: a device has one thing to say at a time, and an answer to many would not fit its memory.
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, JsonRpcResponse.InvalidRequest(null));
            if (tryTake?.Invoke(document.RootElement) == true) return (null, null);
            try {
                return (document.RootElement.Deserialize(JsonRpcJsonContext.Default.JsonRpcRequest), null);
            }
            catch (JsonException) {
                return (null, JsonRpcResponse.InvalidRequest(null));
            }
        }
        catch (JsonException) {
            return (null, JsonRpcResponse.ParseError());
        }
    }

    /// <summary>Runs one message in a scope that has the caller, and answers its response as JSON; null for a notification.</summary>
    public async Task<byte[]?> DispatchAsync(JsonRpcRequest request, IServiceProvider scope, DeviceProtocolCall call,
        CancellationToken cancellationToken) {
        // Whoever holds a link is a device already, so nobody pairs over one.
        var dispatcher = request.Method == DeviceProtocolNames.Pair && call.Link is not null ? _linkPairing
            : OwnMethods.Contains(request.Method) ? _protocol : _application;
        scope.GetRequiredService<DeviceProtocolCallSlot>().Call = call;
        var response = await dispatcher.DispatchAsync(request, scope, cancellationToken).ConfigureAwait(false);
        return request.ShouldSendResponse
            ? JsonSerializer.SerializeToUtf8Bytes(response, dispatcher.JsonOptions.GetTypeInfo(typeof(JsonRpcResponse)))
            : null;
    }

    /// <summary>The JSON of a response the endpoint made itself.</summary>
    public static byte[] Write(JsonRpcResponse response) {
        return JsonSerializer.SerializeToUtf8Bytes(response, JsonRpcJsonContext.Default.JsonRpcResponse);
    }

    /// <summary>The configuration as the device gets it.</summary>
    public static DeviceConfigurationMessage? ToMessage(DeviceConfigurationContent? configuration) {
        return configuration is null
            ? null
            : new DeviceConfigurationMessage { Version = configuration.Version, Content = configuration.Content };
    }

    /// <summary>The command as the device gets it: its clock may be wrong, so it is told how long it has, not until when.</summary>
    public static DeviceCommandMessage? ToMessage(ClientCommandToRun? command, TimeProvider time) {
        return command is null
            ? null
            : new DeviceCommandMessage {
                Id = command.Id.ToString(), Name = command.Name, Arguments = command.Arguments,
                ExpiresInSeconds = Math.Max(0, (int)Math.Floor((command.ExpiresAt - CommandTimes.Now(time)).TotalSeconds)),
                RunsForSeconds = (int)Math.Ceiling(command.RunsFor.TotalSeconds)
            };
    }

    private static JsonSerializerOptions CreateJson() {
        var options = new JsonSerializerOptions(DeviceProtocolJsonContext.Default.Options) {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(DeviceProtocolJsonContext.Default, JsonRpcJsonContext.Default,
                ElarionFrameworkJsonContext.Default)
        };
        options.MakeReadOnly();
        return options;
    }

    private static async ValueTask<Result<DeviceCredentialAnswer>> PairAsync(DevicePairMessage message,
        IServiceProvider services, CancellationToken cancellationToken) {
        var paired = await services.GetRequiredService<IDevices>().PairAsync(new DevicePairingRequest {
            Code = message.Code, Token = message.Token, HardwareId = message.HardwareId
        }, cancellationToken).ConfigureAwait(false);
        return paired.IsSuccess
            ? new DeviceCredentialAnswer { DeviceId = paired.Value.Device.Id, Token = paired.Value.Token }
            : paired.Error;
    }

    private static async ValueTask<Result<DeviceCredentialAnswer>> ReplaceTokenAsync(DeviceReplaceTokenMessage message,
        IServiceProvider services, CancellationToken cancellationToken) {
        var deviceId = services.GetRequiredService<DeviceProtocolCallSlot>().Call!.Device!.Id;
        var replaced = await services.GetRequiredService<IDevices>()
            .ReplaceTokenAsync(deviceId, message.Token, cancellationToken).ConfigureAwait(false);
        return replaced.IsSuccess
            ? new DeviceCredentialAnswer { DeviceId = deviceId, Token = replaced.Value.Token }
            : replaced.Error;
    }

    private async ValueTask<Result<DeviceHelloAnswer>> HelloAsync(DeviceReportMessage message, IServiceProvider services,
        CancellationToken cancellationToken) {
        var call = services.GetRequiredService<DeviceProtocolCallSlot>().Call!;
        // A device that names no version has none: its memory was erased, or it is new.
        var applied = message.Configuration ?? new DeviceAppliedMessage { Version = 0 };
        var received = await ReceiveAsync(message with { Configuration = applied }, call, true, services, cancellationToken)
            .ConfigureAwait(false);
        if (!received.IsSuccess) return received.Error;

        if (call.Link is { } link) link.SaidHello(applied);
        var limit = _kinds.OfflineAfter(call.Device!.Kind);
        var interval = limit is { } silent ? Clamp(silent / 3) : call.Options.ReportInterval;
        return new DeviceHelloAnswer {
            Time = _time.GetUtcNow().ToUnixTimeMilliseconds(), ReportSeconds = (int)interval.TotalSeconds,
            ReconnectSeconds = (int)Math.Ceiling(call.Options.ReconnectSpread.TotalSeconds),
            MaxMessageBytes = call.Options.MaxMessageBytes,
            Configuration = ToMessage(received.Value.Open.Configuration), Command = ToMessage(received.Value.Open.Command, _time),
            Update = received.Value.Update
        };

        static TimeSpan Clamp(TimeSpan value) {
            return TimeSpan.FromSeconds(Math.Clamp(value.TotalSeconds, 10, 3600));
        }
    }

    private async ValueTask<Result<DeviceReportAnswer>> ReportAsync(DeviceReportMessage message, IServiceProvider services,
        CancellationToken cancellationToken) {
        var call = services.GetRequiredService<DeviceProtocolCallSlot>().Call!;
        var received = await ReceiveAsync(message, call, false, services, cancellationToken).ConfigureAwait(false);
        if (!received.IsSuccess) return received.Error;
        return new DeviceReportAnswer {
            Time = _time.GetUtcNow().ToUnixTimeMilliseconds(), DroppedEntries = received.Value.Dropped,
            Configuration = ToMessage(received.Value.Open.Configuration), Command = ToMessage(received.Value.Open.Command, _time),
            Update = received.Value.Update
        };
    }

    // Stores what the device says; over HTTP it also takes what is open, which a link is sent instead.
    private async ValueTask<Result<Received>> ReceiveAsync(DeviceReportMessage message,
        DeviceProtocolCall call, bool started, IServiceProvider services, CancellationToken cancellationToken) {
        if (ToReport(message, call.Link?.Number) is not { } report)
            return AppError.Validation("A command's id is one the server sent, and its state running, succeeded or failed.",
                DeviceErrorCodes.ReportInvalid);
        DeviceUpdateFailure? failure = null;
        if (message.Update is { } failed) {
            if (!Guid.TryParse(failed.Id, out var releaseId))
                return AppError.Validation("An update's id is one the server sent.", DeviceErrorCodes.ReportInvalid);
            failure = new DeviceUpdateFailure { Id = releaseId, Error = failed.Error };
        }

        var devices = services.GetRequiredService<IDevices>();
        var deviceId = call.Device!.Id;
        var receipt = await devices.ReportAsync(deviceId, report, cancellationToken).ConfigureAwait(false);
        if (!receipt.IsSuccess) return receipt.Error;
        // A link is no other case: an update can wait for the next report, and a notification would be a second way.
        var update = await OfferAsync(deviceId, failure, services, cancellationToken).ConfigureAwait(false);
        if (call.Link is not null) return new Received(receipt.Value.DroppedEntries, new DeviceOpenWork(), update);
        var open = await devices.TakeOpenWorkAsync(deviceId, started, cancellationToken).ConfigureAwait(false);
        if (!open.IsSuccess) return open.Error;
        // A device that says a command is running has it.
        var isKnown = report.Command is { } said && open.Value.Command?.Id == said.Id;
        return Fitting(new Received(receipt.Value.DroppedEntries, isKnown ? open.Value with { Command = null } : open.Value, update),
            call.Options.MaxMessageBytes);
    }

    // Each fits by itself, and a device cannot read an answer that is larger than it was told. The configuration goes first: the
    // report that says it is applied is answered with the command, as any call is while the command is open. An update waits for
    // both; it is offered with every answer.
    private static Received Fitting(Received received, int maxMessageBytes) {
        var room = maxMessageBytes - AnswerRest;
        if (received.Open.Configuration is { } configuration) room -= SizeOf(configuration.Content);
        if (received.Open.Command is { } command) {
            if (received.Open.Configuration is not null && SizeOf(command.Arguments) > room)
                received = received with { Open = received.Open with { Command = null } };
            else room -= SizeOf(command.Arguments);
        }

        return received.Update is { } update && (received.Open.Configuration is not null || received.Open.Command is not null)
                                             && JsonSerializer.SerializeToUtf8Bytes(update, DeviceProtocolJsonContext.Default.DeviceUpdateMessage).Length > room
            ? received with { Update = null }
            : received;

        static int SizeOf(JsonElement element) {
            return JsonSerializer.SerializeToUtf8Bytes(element, DeviceProtocolJsonContext.Default.JsonElement).Length;
        }
    }

    private async ValueTask<DeviceUpdateMessage?> OfferAsync(string deviceId, DeviceUpdateFailure? failure,
        IServiceProvider services, CancellationToken cancellationToken) {
        if (services.GetService<IDeviceUpdates>() is not { } updates) return null;
        try {
            return await updates.NextAsync(deviceId, failure, cancellationToken).ConfigureAwait(false) is { } offer
                ? new DeviceUpdateMessage {
                    Id = offer.Id.ToString(), Manifest = offer.Manifest, Signature = Convert.ToBase64String(offer.Signature.Span)
                }
                : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            // What the device reported is stored, so its answer must not say otherwise. The next report asks again.
            _logger?.LogWarning(ex, "Device {DeviceId} was offered no update.", deviceId);
            return null;
        }
    }

    private readonly record struct Received(int Dropped, DeviceOpenWork Open, DeviceUpdateMessage? Update);

    private static DeviceReport? ToReport(DeviceReportMessage message, long? link) {
        ClientCommandReport? command = null;
        if (message.Command is { } outcome) {
            ClientCommandState? state = outcome.State switch {
                DeviceProtocolNames.Running => ClientCommandState.Running,
                DeviceProtocolNames.Succeeded => ClientCommandState.Succeeded,
                DeviceProtocolNames.Failed => ClientCommandState.Failed,
                _ => null
            };
            if (state is null || !Guid.TryParse(outcome.Id, out var id)) return null;
            command = new ClientCommandReport { Id = id, State = state.Value, Result = outcome.Result, Error = outcome.Error };
        }

        return new DeviceReport {
            SoftwareVersion = message.SoftwareVersion, HardwareModel = message.HardwareModel,
            ProtocolVersion = DeviceProtocolNames.Version, RestartReason = message.RestartReason,
            Uptime = message.UptimeSeconds is { } seconds ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, int.MaxValue)) : null,
            Status = message.Status, Link = link, Command = command,
            Entries = message.Entries is null ? [] : [
                .. message.Entries.Select(static entry => new DeviceReportEntry {
                    Kind = entry.Kind, Message = entry.Message, Data = entry.Data, Key = entry.Key, At = ToTime(entry.At)
                })
            ],
            Configuration = message.Configuration switch {
                null => null,
                { Error: { } error } failed => new DeviceConfigurationReport { Failed = failed.Version, Error = error },
                var applied => new DeviceConfigurationReport { Applied = applied.Version }
            }
        };
    }

    // A device that never got the time says something close to 1970, or nonsense: the server's time is there anyway.
    private static DateTimeOffset? ToTime(long? unixMilliseconds) {
        return unixMilliseconds is > 0 and < 253_402_300_800_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds.Value)
            : null;
    }
}

/// <summary>How a message came in, and from which device; only a request to pair has none.</summary>
internal sealed record DeviceProtocolCall(ElarionDeviceProtocolOptions Options, DeviceIdentity? Device,
    DeviceProtocolLink? Link = null);

/// <summary>The call of a scope, for the protocol's own methods.</summary>
internal sealed class DeviceProtocolCallSlot {
    public DeviceProtocolCall? Call { get; set; }
}
