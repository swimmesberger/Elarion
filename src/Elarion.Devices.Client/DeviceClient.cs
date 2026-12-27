using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.DeviceProtocol;

namespace Elarion.Devices.Client;

/// <summary>
/// A device in .NET (spec 0121). <see cref="PairAsync"/> makes it one, then either <see cref="RunAsync"/> holds a link to the
/// server for as long as the device runs, or <see cref="PollAsync"/> asks each time it wakes. Either way it applies
/// configurations and runs commands by the callbacks of its options; over a link it also answers calls.
/// </summary>
/// <example>
/// <code>
/// var options = new DeviceClientOptions {
///         Address = new Uri("https://example.org/device"), Memory = new DeviceClientFile("device.json"), SoftwareVersion = "1.4.2"
///     }
///     .OnConfiguration(ValveJson.Default.ValveSettings, (settings, ct) =&gt; valve.ApplyAsync(settings, ct))
///     .OnCommand("water", ValveJson.Default.Water, ValveJson.Default.Watered, (water, ct) =&gt; valve.WaterAsync(water, ct));
/// await using var client = new DeviceClient(options);
/// if (!await client.IsPairedAsync(ct)) await client.PairAsync(code, cancellationToken: ct);
/// await client.RunAsync(ct);
/// </code>
/// </example>
public sealed partial class DeviceClient : IAsyncDisposable {
    /// <summary>After this long a command is reported as running, so that it is not taken for one that never began.</summary>
    internal static readonly TimeSpan RunningAfter = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);
    private const int MaxErrorLength = 500;
    private const int UnknownCall = -32601;
    private const int FailedCall = -32000;

    private readonly HttpMessageInvoker _http;
    private readonly DeviceClientOptions _options;
    private readonly bool _ownsHttp;
    private readonly long _startedAt;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private volatile string? _executing;
    private volatile DeviceClientLink? _link;
    private volatile string? _knownToRun;
    private Task _answering = Task.CompletedTask;
    private int _maxMessageBytes = DeviceProtocolNames.MaxMessageBytes;
    private int _running;
    private DeviceClientState? _state;

    /// <summary>Creates the client. It does nothing by itself.</summary>
    public DeviceClient(DeviceClientOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Address.IsAbsoluteUri || options.Address.Scheme is not ("https" or "http"))
            throw new ArgumentException("The address of the device protocol is an http or https URL.", nameof(options));
        _options = options;
        _startedAt = options.Time.GetTimestamp();
        _ownsHttp = options.Http is null;
        _http = options.Http ?? new HttpClient();
    }

    /// <summary>Whether a link is open and the server answered its hello.</summary>
    public bool IsLinked => _link is not null;

    /// <summary>How often the server wants a report, once it said so.</summary>
    public TimeSpan ReportInterval { get; private set; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether the device has a credential.</summary>
    public async ValueTask<bool> IsPairedAsync(CancellationToken cancellationToken = default) {
        return (await StateAsync(cancellationToken).ConfigureAwait(false)).Token is not null;
    }

    /// <summary>
    /// Pairs the device with the code an operator was given; answers its id. When the answer is lost, call it again with the same
    /// code: the token was stored before the request, and the server answers the same.
    /// </summary>
    /// <param name="code">The code.</param>
    /// <param name="hardwareId">What identifies its chip, so that the server recognizes a device that lost its memory.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DeviceClientException">The server could not be reached.</exception>
    public async Task<Result<string>> PairAsync(string code, string? hardwareId = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var state = await ChangeAsync(static state => state with { PairingToken = state.PairingToken ?? NewToken() },
            cancellationToken).ConfigureAwait(false);
        var message = new DevicePairMessage { Code = code, Token = state.PairingToken, HardwareId = hardwareId };
        var answer = await PostAsync(DeviceProtocolNames.Pair, message, DeviceProtocolJsonContext.Default.DevicePairMessage,
            DeviceProtocolJsonContext.Default.DeviceCredentialAnswer, null, cancellationToken).ConfigureAwait(false);
        if (!answer.IsSuccess) return answer.Error;

        // The device begins anew: what it had applied and run belonged to its last pairing.
        await ChangeAsync(before => new DeviceClientState { DeviceId = answer.Value.DeviceId, Token = before.PairingToken },
            cancellationToken).ConfigureAwait(false);
        return answer.Value.DeviceId;
    }

    /// <summary>Renews the token. The one before stays good until the new one signed in, so a lost answer locks nobody out.</summary>
    /// <exception cref="DeviceClientException">The server could not be reached; the next call finds out which token is good.</exception>
    public async Task<Result<Unit>> ReplaceTokenAsync(CancellationToken cancellationToken = default) {
        while (true) {
            var isRepeated = (await StateAsync(cancellationToken).ConfigureAwait(false)).PreviousToken is not null;
            // A token that did not sign in yet is asked for again: the request that named it may be what was lost, and then the one
            // before is the only one the server knows.
            var state = await ChangeAsync(static state => state.PreviousToken is null
                ? state with { Token = NewToken(), PreviousToken = state.Token }
                : state, cancellationToken).ConfigureAwait(false);
            Result<DeviceCredentialAnswer> answer;
            try {
                answer = await PostAsync(DeviceProtocolNames.ReplaceToken, new DeviceReplaceTokenMessage { Token = state.Token! },
                    DeviceProtocolJsonContext.Default.DeviceReplaceTokenMessage,
                    DeviceProtocolJsonContext.Default.DeviceCredentialAnswer, Authorization(state, state.PreviousToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DeviceClientException ex) when (ex.Status == 401 && isRepeated) {
                // The new one signed in since, which ended the one before. It is renewed itself then.
                await ChangeAsync(now => now.Token == state.Token ? now with { PreviousToken = null } : now, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (answer.IsSuccess) return Unit.Value;
            await ChangeAsync(now => now.Token == state.Token ? now with { Token = state.PreviousToken, PreviousToken = null } : now,
                cancellationToken).ConfigureAwait(false);
            return answer.Error;
        }
    }

    /// <summary>
    /// Holds a link to the server until <paramref name="cancellationToken"/> is cancelled. A link that is lost is opened again
    /// after a random part of the time the server names, and after each attempt that fails later, up to five minutes.
    /// </summary>
    /// <returns>Why it is of no use to go on.</returns>
    public async Task<DeviceClientEnd> RunAsync(CancellationToken cancellationToken) {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("The client is running already.");
        var told = Channel.CreateUnbounded<(string Method, JsonElement Parameters)>(new UnboundedChannelOptions {
            SingleReader = true
        });
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _life = running.Token;
        // One worker for all links: a configuration that is being applied goes on while the link is opened again.
        var worker = WorkAsync(told.Reader, running.Token);
        var spread = TimeSpan.Zero;
        try {
            for (var failures = 0;;) {
                TimeSpan? retryAfter = null;
                try {
                    var (status, helloSpread) = await HoldLinkAsync(told.Writer, running.Token).ConfigureAwait(false);
                    if (status == 4001) return DeviceClientEnd.Replaced;
                    // Blocked, retired or paired again: the next attempt is told which, and there is no fleet to spread.
                    (failures, spread) = (0, status == 1008 ? TimeSpan.FromSeconds(1) : helloSpread);
                }
                catch (DeviceClientException ex) when (ex.Status is 401 or 403) {
                    return ex.Status == 401 ? DeviceClientEnd.Unknown : DeviceClientEnd.Blocked;
                }
                catch (DeviceClientException ex) {
                    failures++;
                    retryAfter = ex.RetryAfter;
                    _options.OnProblem?.Invoke(ex);
                }

                await Task.Delay(DelayOf(failures, spread, retryAfter), _options.Time, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            await running.CancelAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(false);
            await _update.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _answering.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _life = null;
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>
    /// Asks once by <c>POST</c>, for a device that sleeps: says hello, applies the configuration and runs the commands that are
    /// open, and answers when none is left. Ask again after <see cref="ReportInterval"/> at the latest.
    /// </summary>
    /// <exception cref="DeviceClientException">The server could not be reached, or refused the device.</exception>
    public async Task<Result<Unit>> PollAsync(CancellationToken cancellationToken = default) {
        var state = await StateAsync(cancellationToken).ConfigureAwait(false);
        var hello = await SignedInPostAsync(DeviceProtocolNames.Hello, Hello(state),
            DeviceProtocolJsonContext.Default.DeviceReportMessage, DeviceProtocolJsonContext.Default.DeviceHelloAnswer,
            cancellationToken).ConfigureAwait(false);
        if (!hello.IsSuccess) return hello.Error;
        Take(hello.Value);
        await DoOpenWorkAsync(hello.Value.Configuration, hello.Value.Command, cancellationToken).ConfigureAwait(false);
        await InstallNotedAsync(cancellationToken).ConfigureAwait(false);
        return Unit.Value;
    }

    /// <summary>Reports now, over the link when there is one.</summary>
    /// <exception cref="DeviceClientException">
    /// The server could not be reached. Report the same again; entries with a key are stored once.
    /// </exception>
    public async Task<Result<Unit>> ReportAsync(DeviceClientReport report, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(report);
        var message = new DeviceReportMessage {
            Status = report.Status ?? _options.Status?.Invoke(), UptimeSeconds = Uptime(),
            Entries = report.Entries.Count == 0 ? null : [
                .. report.Entries.Select(static entry => new DeviceEntryMessage {
                    Kind = entry.Kind, Message = entry.Message, Data = entry.Data, Key = entry.Key,
                    At = entry.At?.ToUnixTimeMilliseconds()
                })
            ]
        };
        var answer = await SendReportAsync(message, cancellationToken).ConfigureAwait(false);
        if (!answer.IsSuccess) return answer.Error;
        await DoOpenWorkAsync(answer.Value.Configuration, answer.Value.Command, cancellationToken).ConfigureAwait(false);
        await InstallNotedAsync(cancellationToken).ConfigureAwait(false);
        return Unit.Value;
    }

    /// <summary>Calls an operation of the application, over the link when there is one.</summary>
    /// <exception cref="DeviceClientException">The server could not be reached; it may have run the operation.</exception>
    public async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(string operation, TRequest request,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        return _link is { } link
            ? await AskAsync(link, operation, request, requestType, responseType, cancellationToken).ConfigureAwait(false)
            : await SignedInPostAsync(operation, request, requestType, responseType, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() {
        if (_ownsHttp) _http.Dispose();
        _stateGate.Dispose();
        _commandGate.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// How long to wait: a random part of the spread after a link that worked, so that a fleet does not return at once; after
    /// failures twice as long each time.
    /// </summary>
    internal static TimeSpan DelayOf(int failures, TimeSpan spread, TimeSpan? retryAfter) {
        if (failures == 0) return spread * Random.Shared.NextDouble();
        var longest = FirstRetry * Math.Pow(2, Math.Min(failures - 1, 10));
        var delay = (longest < LongestRetry ? longest : LongestRetry) * (0.5 + Random.Shared.NextDouble() / 2);
        return retryAfter is { } asked && asked > delay ? asked + delay : delay;
    }

    // Opens a link and serves it to its end; answers its close status and the spread the hello named.
    private async Task<(int? Status, TimeSpan Spread)> HoldLinkAsync(ChannelWriter<(string, JsonElement)> told,
        CancellationToken cancellationToken) {
        // What comes right after the hello's answer waits until this link is the one to report over.
        var early = new Queue<(string, JsonElement)>();
        var open = false;
        using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var link = new DeviceClientLink(await ConnectAsync(cancellationToken).ConfigureAwait(false), _options.Time,
            (method, parameters) => {
                lock (early)
                    if (open) told.TryWrite((method, parameters));
                    else early.Enqueue((method, parameters));
            }, (asking, id, method, parameters) => {
                // Read one after the other, so nobody else adds to it. What is left of it has no link to answer over.
                var answer = TryAsync(() => AnswerAsync(asking, id, method, parameters, held.Token));
                _answering = _answering.IsCompleted ? answer : Task.WhenAll(_answering, answer);
            });
        var reading = link.ReadAsync(held.Token);
        var reporting = Task.CompletedTask;
        try {
            var state = await StateAsync(cancellationToken).ConfigureAwait(false);
            var hello = await AskAsync(link, DeviceProtocolNames.Hello, Hello(state),
                DeviceProtocolJsonContext.Default.DeviceReportMessage, DeviceProtocolJsonContext.Default.DeviceHelloAnswer,
                cancellationToken).ConfigureAwait(false);
            if (!hello.IsSuccess)
                throw new DeviceClientException($"The server refused the hello: {hello.Error.Message} ({hello.Error.Code})");

            Take(hello.Value);
            _link = link;
            lock (early) {
                open = true;
                while (early.TryDequeue(out var message)) told.TryWrite(message);
            }

            reporting = ReportRegularlyAsync(held.Token);
            var status = await reading.ConfigureAwait(false);
            return (status, TimeSpan.FromSeconds(hello.Value.ReconnectSeconds));
        }
        catch (DeviceClientException) when (link.HasEnded) {
            if (await reading.ConfigureAwait(false) == 4001) return (4001, TimeSpan.Zero); // before it could say hello
            throw;
        }
        finally {
            _link = null;
            await link.CloseAsync().ConfigureAwait(false);
            await held.CancelAsync().ConfigureAwait(false);
            await reporting.ConfigureAwait(false);
            await ((Task)reading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // Somebody waits for it, so it waits for nothing: not for a command that runs, nor for the configuration.
    private async Task AnswerAsync(DeviceClientLink link, JsonElement id, string name, JsonElement parameters,
        CancellationToken cancellationToken) {
        await Task.Yield(); // the link reads on
        byte[] message;
        if (!_options.Calls.TryGetValue(name, out var answer))
            message = DeviceClientMessages.WriteError(id, UnknownCall, $"This device does not know the call '{Shorten(name)}'.");
        else
            try {
                var result = await answer(parameters.ValueKind == JsonValueKind.Undefined ? JsonElement.Parse("{}") : parameters,
                    cancellationToken).ConfigureAwait(false);
                message = DeviceClientMessages.WriteResult(id, result);
                if (message.Length > _maxMessageBytes)
                    message = DeviceClientMessages.WriteError(id, FailedCall, $"The answer has {message.Length} bytes; the server takes {_maxMessageBytes}.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                message = DeviceClientMessages.WriteError(id, FailedCall, Shorten(ex.Message));
            }

        await link.SendAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReportRegularlyAsync(CancellationToken cancellationToken) {
        try {
            while (true) {
                await Task.Delay(ReportInterval, _options.Time, cancellationToken).ConfigureAwait(false);
                await TryAsync(async () => {
                    var report = await ReportAsync(new DeviceClientReport(), cancellationToken).ConfigureAwait(false);
                    if (!report.IsSuccess) throw Refused(report.Error);
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // The link ended.
        }
    }

    // What the server says on links, in its order. A command does not hold up the configuration after it.
    private async Task WorkAsync(ChannelReader<(string Method, JsonElement Parameters)> told, CancellationToken cancellationToken) {
        var begun = Task.CompletedTask;
        var newest = 0L;
        try {
            await foreach (var (method, parameters) in told.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await TryAsync(async () => {
                    if (method == DeviceProtocolNames.Configure
                        && parameters.Deserialize(DeviceProtocolJsonContext.Default.DeviceConfigurationMessage) is { } configuration
                        && await ApplyAsync(configuration, cancellationToken).ConfigureAwait(false) is { } applied) {
                        Volatile.Write(ref newest, applied.Version);
                        // Not waited for: a newer version may be next, and then this one is not said any more.
                        Begin(TryAsync(() => ReportUntilStoredAsync(new DeviceReportMessage { Configuration = applied },
                            () => Volatile.Read(ref newest) == applied.Version, cancellationToken)));
                    }

                    if (method == DeviceProtocolNames.Command
                        && parameters.Deserialize(DeviceProtocolJsonContext.Default.DeviceCommandMessage) is { } next) {
                        Begin(TryAsync(() => ExecuteAndReportAsync(next, cancellationToken)));
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // The device stops.
        }

        await begun.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        void Begin(Task work) {
            begun = begun.IsCompleted ? work : Task.WhenAll(begun, work);
        }
    }

    private async Task ExecuteAndReportAsync(DeviceCommandMessage command, CancellationToken cancellationToken) {
        if (await ExecuteAsync(command, cancellationToken).ConfigureAwait(false) is { } outcome)
            await ReportUntilStoredAsync(new DeviceReportMessage { Command = outcome }, static () => true, cancellationToken)
                .ConfigureAwait(false);
    }

    // The server asks again only on the next link. A link can hold for weeks, so what it failed to store is said again on this one.
    private async Task ReportUntilStoredAsync(DeviceReportMessage report, Func<bool> isStillTrue,
        CancellationToken cancellationToken) {
        for (var failures = 1; isStillTrue(); failures++) {
            var answer = await ReportOutcomeAsync(report, cancellationToken).ConfigureAwait(false);
            if (answer.IsSuccess) return;
            // Any other refusal would be the same the next time.
            if (answer.Error.Kind != ErrorKind.Internal) throw Refused(answer.Error);
            _options.OnProblem?.Invoke(Refused(answer.Error));
            await Task.Delay(DelayOf(failures, TimeSpan.Zero, null), _options.Time, cancellationToken).ConfigureAwait(false);
        }
    }

    // For a device that asks: one thing after the other until nothing is open.
    private async Task DoOpenWorkAsync(DeviceConfigurationMessage? configuration, DeviceCommandMessage? command,
        CancellationToken cancellationToken) {
        while (configuration is not null || command is not null) {
            // Called by a command that reports: the next one is answered again when this one has ended.
            if (_executing is not null) command = null;
            var applied = configuration is null ? null : await ApplyAsync(configuration, cancellationToken).ConfigureAwait(false);
            var outcome = command is null ? null : await ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
            if (applied is null && outcome is null) return;
            var answer = await ReportOutcomeAsync(new DeviceReportMessage { Configuration = applied, Command = outcome },
                cancellationToken).ConfigureAwait(false);
            if (!answer.IsSuccess) throw Refused(answer.Error);
            (configuration, command) = (answer.Value.Configuration, answer.Value.Command);
        }
    }

    // A result the server does not take, one that is too large for example, must not leave the command without an end.
    private async Task<Result<DeviceReportAnswer>> ReportOutcomeAsync(DeviceReportMessage report,
        CancellationToken cancellationToken) {
        Result<DeviceReportAnswer> answer;
        try {
            answer = await SendReportAsync(report, cancellationToken).ConfigureAwait(false);
        }
        catch (DeviceClientException ex) when (ex.Status == 413 && report.Command is { Result: not null }) {
            answer = AppError.Validation(ex.Message);
        }

        if (answer.IsSuccess || answer.Error.Kind != ErrorKind.Validation || report.Command is not { Result: not null } outcome)
            return answer;
        var refused = await EndAsync(outcome.Id, false, null, $"The server refused the result: {answer.Error.Message}",
            cancellationToken).ConfigureAwait(false);
        return await SendReportAsync(report with { Command = refused }, cancellationToken).ConfigureAwait(false);
    }

    // Null when it has nothing to say: it runs with this version already.
    private async Task<DeviceAppliedMessage?> ApplyAsync(DeviceConfigurationMessage configuration,
        CancellationToken cancellationToken) {
        var state = await StateAsync(cancellationToken).ConfigureAwait(false);
        if (configuration.Version < state.ConfigurationVersion) return null;
        if (configuration.Version > state.ConfigurationVersion) {
            if (_options.Configuration is not { } apply)
                return new DeviceAppliedMessage { Version = configuration.Version, Error = "This device takes no configuration." };
            try {
                await apply(configuration.Content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                return new DeviceAppliedMessage { Version = configuration.Version, Error = Shorten(ex.Message) };
            }

            await ChangeAsync(before => before with { ConfigurationVersion = configuration.Version }, cancellationToken)
                .ConfigureAwait(false);
        }

        return new DeviceAppliedMessage { Version = configuration.Version };
    }

    // Null when it came too late to begin.
    private async Task<DeviceOutcomeMessage?> ExecuteAsync(DeviceCommandMessage command, CancellationToken cancellationToken) {
        // It arrives again when the server does not know that it runs: what was said of it may be lost.
        if (_executing == command.Id) {
            _knownToRun = command.Id;
            return Running(command.Id);
        }

        var receivedAt = _options.Time.GetTimestamp();
        // The server can give one up that still runs here and send the next.
        await _commandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            return await ExecuteAsync(command, receivedAt, cancellationToken).ConfigureAwait(false);
        }
        finally {
            _commandGate.Release();
        }
    }

    private async Task<DeviceOutcomeMessage?> ExecuteAsync(DeviceCommandMessage command, long receivedAt,
        CancellationToken cancellationToken) {
        var state = await StateAsync(cancellationToken).ConfigureAwait(false);
        if (state.LastCommand is { } last && last.Id == command.Id)
            return last.Succeeded is not null
                ? Outcome(last)
                : await EndAsync(command.Id, false, null, "The device restarted before the command had ended.", cancellationToken)
                    .ConfigureAwait(false);
        if (_options.Time.GetElapsedTime(receivedAt) >= TimeSpan.FromSeconds(command.ExpiresInSeconds)) return null;
        if (!_options.Commands.TryGetValue(command.Name, out var run))
            return await EndAsync(command.Id, false, null, $"This device does not know the command '{command.Name}'.",
                cancellationToken).ConfigureAwait(false);

        _executing = command.Id;
        try {
            await ChangeAsync(before => before with { LastCommand = new DeviceClientCommand { Id = command.Id } }, cancellationToken)
                .ConfigureAwait(false);
            var limit = RunningAfter + TimeSpan.FromSeconds(command.RunsForSeconds);
            using var late = new CancellationTokenSource(limit, _options.Time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(late.Token, cancellationToken);
            try {
                var ended = run(command.Arguments, either.Token).AsTask();
                if (await Task.WhenAny(ended, Task.Delay(RunningAfter, _options.Time, either.Token)).ConfigureAwait(false) != ended
                    && _knownToRun != command.Id)
                    await TryAsync(() => SendReportAsync(new DeviceReportMessage { Command = Running(command.Id) },
                        cancellationToken)).ConfigureAwait(false);
                var result = await ended.ConfigureAwait(false);
                return await EndAsync(command.Id, true, result, null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                var error = ex is OperationCanceledException && late.IsCancellationRequested
                    ? $"It took longer than {command.RunsForSeconds} seconds."
                    : ex.Message;
                return await EndAsync(command.Id, false, null, error, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            _executing = null;
        }
    }

    // Stored before it is reported (FR-045): an answer that is lost, or a restart, and the command is answered from here.
    private async Task<DeviceOutcomeMessage> EndAsync(string id, bool succeeded, JsonElement? result, string? error,
        CancellationToken cancellationToken) {
        var ended = new DeviceClientCommand {
            Id = id, Succeeded = succeeded, Result = result, Error = error is null ? null : Shorten(error)
        };
        await ChangeAsync(state => state with { LastCommand = ended }, cancellationToken).ConfigureAwait(false);
        return Outcome(ended);
    }

    private static DeviceOutcomeMessage Running(string id) {
        return new DeviceOutcomeMessage { Id = id, State = DeviceProtocolNames.Running };
    }

    private static DeviceOutcomeMessage Outcome(DeviceClientCommand command) {
        return new DeviceOutcomeMessage {
            Id = command.Id, State = command.Succeeded == true ? DeviceProtocolNames.Succeeded : DeviceProtocolNames.Failed,
            Result = command.Result, Error = command.Error
        };
    }

    private DeviceReportMessage Hello(DeviceClientState state) {
        return new DeviceReportMessage {
            SoftwareVersion = _options.SoftwareVersion, HardwareModel = _options.HardwareModel,
            RestartReason = _options.RestartReason, UptimeSeconds = Uptime(), Status = _options.Status?.Invoke(),
            Configuration = state.ConfigurationVersion == 0 ? null : new DeviceAppliedMessage { Version = state.ConfigurationVersion }
        };
    }

    private long Uptime() {
        return (long)_options.Time.GetElapsedTime(_startedAt).TotalSeconds;
    }

    private void Take(DeviceHelloAnswer hello) {
        ReportInterval = TimeSpan.FromSeconds(Math.Max(1, hello.ReportSeconds));
        _maxMessageBytes = hello.MaxMessageBytes;
        Note(hello.Update);
    }

    private async Task<Result<DeviceReportAnswer>> SendReportAsync(DeviceReportMessage report, CancellationToken cancellationToken) {
        var answer = await CallAsync(DeviceProtocolNames.Report, report, DeviceProtocolJsonContext.Default.DeviceReportMessage,
            DeviceProtocolJsonContext.Default.DeviceReportAnswer, cancellationToken).ConfigureAwait(false);
        if (answer.IsSuccess) Note(answer.Value.Update);
        return answer;
    }

    private async Task<Result<TAnswer>> AskAsync<TMessage, TAnswer>(DeviceClientLink link, string method, TMessage message,
        JsonTypeInfo<TMessage> messageType, JsonTypeInfo<TAnswer> answerType, CancellationToken cancellationToken) {
        var answer = await link.CallAsync(id => Write(id, method, message, messageType), cancellationToken).ConfigureAwait(false);
        return DeviceClientMessages.Read(answer, answerType);
    }

    private byte[] Write<TMessage>(long id, string method, TMessage message, JsonTypeInfo<TMessage> type) {
        var json = DeviceClientMessages.Write(id, method, message, type);
        // Sent, it would only end the link.
        return json.Length <= _maxMessageBytes ? json : throw new DeviceClientException(
            $"The message '{method}' has {json.Length} bytes; the server takes {_maxMessageBytes}.", 413);
    }

    private Task<Result<TAnswer>> SignedInPostAsync<TMessage, TAnswer>(string method, TMessage message,
        JsonTypeInfo<TMessage> messageType, JsonTypeInfo<TAnswer> answerType, CancellationToken cancellationToken) {
        return SignedInAsync(authorization => PostAsync(method, message, messageType, answerType, authorization, cancellationToken),
            cancellationToken);
    }

    private Task<WebSocket> ConnectAsync(CancellationToken cancellationToken) {
        return SignedInAsync(async authorization => {
            try {
                return await (_options.Connect ?? OpenSocketAsync)(_options.Address, authorization, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or DeviceClientException)) {
                throw new DeviceClientException($"No link to {_options.Address}: {ex.Message}", innerException: ex);
            }
        }, cancellationToken);
    }

    // With the token before when the server does not know the new one: the request that was to replace it never arrived.
    private async Task<T> SignedInAsync<T>(Func<string, Task<T>> call, CancellationToken cancellationToken) {
        var state = await StateAsync(cancellationToken).ConfigureAwait(false);
        T answer;
        try {
            answer = await call(Authorization(state, state.Token)).ConfigureAwait(false);
        }
        catch (DeviceClientException ex) when (ex.Status == 401 && state.PreviousToken is { } previous) {
            answer = await call(Authorization(state, previous)).ConfigureAwait(false);
            await ChangeAsync(now => now with { Token = previous, PreviousToken = null }, cancellationToken).ConfigureAwait(false);
            return answer;
        }

        if (state.PreviousToken is not null)
            await ChangeAsync(now => now.Token == state.Token ? now with { PreviousToken = null } : now, cancellationToken)
                .ConfigureAwait(false);
        return answer;
    }

    private async Task<Result<TAnswer>> PostAsync<TMessage, TAnswer>(string method, TMessage message,
        JsonTypeInfo<TMessage> messageType, JsonTypeInfo<TAnswer> answerType, string? authorization,
        CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Address) {
            Content = new ByteArrayContent(Write(1, method, message, messageType)) {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
            }
        };
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        try {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new DeviceClientException($"{_options.Address} answered {(int)response.StatusCode}.",
                    (int)response.StatusCode, response.Headers.RetryAfter?.Delta);
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var answer = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return DeviceClientMessages.Read(answer.RootElement, answerType);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)) {
            throw new DeviceClientException($"No answer from {_options.Address}: {ex.Message}", innerException: ex);
        }
    }

    private static async ValueTask<WebSocket> OpenSocketAsync(Uri address, string authorization, CancellationToken cancellationToken) {
        var socket = new ClientWebSocket();
        try {
            socket.Options.AddSubProtocol(DeviceProtocolNames.Subprotocol);
            socket.Options.SetRequestHeader("Authorization", authorization);
            socket.Options.CollectHttpResponseDetails = true;
            // A server that is gone without a word is noticed as the server notices the device.
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            var link = new UriBuilder(address) { Scheme = address.Scheme == "https" ? "wss" : "ws" }.Uri;
            await socket.ConnectAsync(link, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch (WebSocketException ex) {
            var status = (int)socket.HttpStatusCode;
            var wait = socket.HttpResponseHeaders?.FirstOrDefault(static header =>
                header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
            socket.Dispose();
            throw new DeviceClientException($"No link to {address}: {ex.Message}", status == 0 ? null : status,
                int.TryParse(wait, out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null, ex);
        }
        catch {
            socket.Dispose();
            throw;
        }
    }

    private static string Authorization(DeviceClientState state, string? token) {
        return token is null
            ? throw new InvalidOperationException("The device is not paired: call PairAsync first.")
            : $"Bearer {state.DeviceId}.{token}";
    }

    private async ValueTask<DeviceClientState> StateAsync(CancellationToken cancellationToken) {
        return Volatile.Read(ref _state) ?? await ChangeAsync(static state => state, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeviceClientState> ChangeAsync(Func<DeviceClientState, DeviceClientState> change,
        CancellationToken cancellationToken) {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var before = _state ?? await _options.Memory.LoadAsync(cancellationToken).ConfigureAwait(false);
            var after = change(before);
            if (after != before) await _options.Memory.SaveAsync(after, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _state, after);
            return after;
        }
        finally {
            _stateGate.Release();
        }
    }

    private async Task TryAsync(Func<Task> work) {
        try {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            // The next hello says what is applied, and the server repeats a command that has no outcome.
            _options.OnProblem?.Invoke(ex);
        }
    }

    private static DeviceClientException Refused(AppError error) {
        return new DeviceClientException($"The server refused the report: {error.Message} ({error.Code})");
    }

    private static string NewToken() {
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    }

    private static string Shorten(string text) {
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }
}
