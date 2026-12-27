using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Elarion.Connections.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections;

/// <summary>The rules of <see cref="IClientCalls"/>; scoped, for the unit of work of the caller.</summary>
internal sealed class ClientCalls(
    ClientCallCatalog catalog,
    ClientCallDelivery delivery,
    IElarionJsonSerialization json,
    IServiceProvider services,
    IClientCallRelay? relay = null,
    ILogger<ClientCalls>? logger = null) : IClientCalls {
    private readonly ILogger _logger = logger ?? NullLogger<ClientCalls>.Instance;

    /// <inheritdoc />
    public async ValueTask<Result<TResult>> CallAsync<TResult>(ClientCallTarget target, IClientCall<TResult> call,
        ClientCallOptions? options = null, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(call);
        var declared = catalog.Get(call.GetType());
        var timeout = options?.Timeout ?? declared.Timeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, ClientCallLimits.ShortestTimeout, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, ClientCallLimits.LongestTimeout, nameof(options));
        if (services.GetService<IUnitOfWork>() is { IsOpen: true })
            throw new InvalidOperationException(
                $"The client call '{declared.Name}' was made inside an open transaction, which would stay open for as long as "
                + "the client takes, and a rollback would not undo what the client did. Mark the command [NoTransaction], and "
                + "open a unit of work of its own around what it writes.");

        var arguments = JsonSerializer.SerializeToUtf8Bytes(call, json.GetTypeInfo(declared.CallType));
        if (arguments.Length > ClientCallLimits.MaxBytes)
            throw new ArgumentException(
                $"The arguments of the client call '{declared.Name}' are larger than {ClientCallLimits.MaxBytes} bytes of JSON.",
                nameof(call));
        // A type without JSON metadata is the application's mistake: said here, not after the client did something.
        if (declared.ResultType != typeof(Unit)) json.GetTypeInfo(declared.ResultType);

        cancellationToken.ThrowIfCancellationRequested();
        using var activity = ConnectionTelemetry.StartCall(declared.Name);
        var started = Stopwatch.GetTimestamp();
        string? code = "cancelled";
        try {
            var reply = await delivery.DeliverAsync(target, declared, call, timeout, null, cancellationToken)
                .ConfigureAwait(false);
            // A connection id is of one node only; a principal can have another connection elsewhere.
            if (reply.PassedOver && relay is not null && (target.PrincipalId is not null || !delivery.Holds(target)))
                reply = await RelayAsync(relay, target, declared, arguments, timeout - Stopwatch.GetElapsedTime(started), reply,
                    cancellationToken).ConfigureAwait(false);
            var error = ErrorOf(declared.Name, reply);
            code = error?.Code;
            return error is null ? (TResult)reply.Result! : error;
        }
        finally {
            ConnectionTelemetry.RecordCall(activity, declared.Name, code, Stopwatch.GetElapsedTime(started));
        }
    }

    private async ValueTask<ClientCallReply> RelayAsync(IClientCallRelay relay, ClientCallTarget target,
        ClientCallDescriptor declared, byte[] arguments, TimeSpan left, ClientCallReply here,
        CancellationToken cancellationToken) {
        if (left <= TimeSpan.Zero) return here;

        var answer = await relay.RelayAsync(new ClientCallRequest {
            Target = target, Name = declared.Name, Arguments = Encoding.UTF8.GetString(arguments), Timeout = left
        }, cancellationToken).ConfigureAwait(false);
        if (answer.Outcome == ClientCallOutcome.NotConnected) return here;

        var reply = new ClientCallReply(answer.Outcome) { Error = answer.Error };
        if (answer.Outcome != ClientCallOutcome.Answered) return reply;
        if (declared.ResultType == typeof(Unit)) return reply with { Result = Unit.Value };

        try {
            if (answer.Result is { } result && JsonSerializer.Deserialize(result, json.GetTypeInfo(declared.ResultType)) is { } value)
                return reply with { Result = value };
        }
        catch (JsonException) {
            // Said below, without the message, which can quote the answer.
        }

        _logger.LogWarning(
            "The answer to the client call {ClientCall} from another node does not fit its declaration on this one. Do both nodes "
            + "run the same version?", declared.Name);
        return new ClientCallReply(ClientCallOutcome.NoAnswer);
    }

    private static AppError? ErrorOf(string name, ClientCallReply reply) {
        return reply.Outcome switch {
            ClientCallOutcome.Answered => null,
            ClientCallOutcome.NotConnected => AppError.Conflict(
                "The client is not connected.", ClientCallErrorCodes.NotConnected),
            ClientCallOutcome.Busy => AppError.Conflict(
                "The client is busy with other calls.", ClientCallErrorCodes.Busy),
            ClientCallOutcome.Unsupported => AppError.Conflict(
                $"The client does not know the call '{name}'.", ClientCallErrorCodes.CallUnsupported),
            ClientCallOutcome.Failed => AppError.Conflict(
                string.IsNullOrWhiteSpace(reply.Error) ? "The client answered with an error." : reply.Error,
                ClientCallErrorCodes.CallFailed),
            _ => AppError.Conflict(
                "The client did not answer. It may have done what it was asked.", ClientCallErrorCodes.NoAnswer)
        };
    }
}
