using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.DeviceReleases;

namespace Elarion.Devices.Client;

/// <summary>What a <see cref="DeviceClient"/> is: where its server is, what it says of itself, and what it can do.</summary>
public sealed class DeviceClientOptions {
    /// <summary>The address of the host's <c>MapElarionDeviceProtocol</c>, for example <c>https://example.org/device</c>.</summary>
    public required Uri Address { get; init; }

    /// <summary>Where the device keeps what it must still know after a restart; the process's memory unless set.</summary>
    public IDeviceClientMemory Memory { get; init; } = new DeviceClientProcessMemory();

    /// <summary>The version of its software.</summary>
    public string? SoftwareVersion { get; init; }

    /// <summary>The version of its hardware.</summary>
    public string? HardwareModel { get; init; }

    /// <summary>Why it started, for example <c>power-on</c>.</summary>
    public string? RestartReason { get; init; }

    /// <summary>What sends requests; a new <see cref="HttpClient"/> unless set, which the client then disposes.</summary>
    public HttpMessageInvoker? Http { get; init; }

    /// <summary>
    /// Opens a WebSocket to the address with this <c>Authorization</c> header and the subprotocol; <see cref="ClientWebSocket"/>
    /// unless set. It throws <see cref="DeviceClientException"/> with the status of a server that refused.
    /// </summary>
    public Func<Uri, string, CancellationToken, ValueTask<WebSocket>>? Connect { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Is told of what went wrong and is tried again: a link that was lost, a server that does not answer. It is for a log.
    /// </summary>
    public Action<Exception>? OnProblem { get; init; }

    internal Func<JsonElement, CancellationToken, ValueTask>? Configuration { get; private set; }

    internal Dictionary<string, Func<JsonElement, CancellationToken, ValueTask<JsonElement?>>> Commands { get; } =
        new(StringComparer.Ordinal);

    internal Dictionary<string, Func<JsonElement, CancellationToken, ValueTask<JsonElement?>>> Calls { get; } =
        new(StringComparer.Ordinal);

    internal Func<JsonElement>? Status { get; private set; }

    internal DeviceClientSoftware? Software { get; private set; }

    internal Func<DeviceClientUpdate, CancellationToken, ValueTask>? Install { get; private set; }

    /// <summary>
    /// Sets how a configuration is applied. Store it as well: after a restart the server sends only a newer one. What
    /// <paramref name="apply"/> throws is reported as the reason why it could not be applied.
    /// </summary>
    public DeviceClientOptions OnConfiguration<TConfiguration>(JsonTypeInfo<TConfiguration> type,
        Func<TConfiguration, CancellationToken, ValueTask> apply) {
        Configuration = (content, cancellationToken) => apply(Read(content, type), cancellationToken);
        return this;
    }

    /// <summary>
    /// Sets what runs the command <paramref name="name"/>. What it returns is the command's result; what it throws is reported
    /// as the reason why the command failed.
    /// </summary>
    public DeviceClientOptions OnCommand<TArguments, TResult>(string name, JsonTypeInfo<TArguments> arguments,
        JsonTypeInfo<TResult> result, Func<TArguments, CancellationToken, ValueTask<TResult>> run) {
        Commands[name] = async (json, cancellationToken) => JsonSerializer.SerializeToElement(
            await run(Read(json, arguments), cancellationToken).ConfigureAwait(false), result);
        return this;
    }

    /// <summary>Sets what runs the command <paramref name="name"/>, which has no result.</summary>
    public DeviceClientOptions OnCommand<TArguments>(string name, JsonTypeInfo<TArguments> arguments,
        Func<TArguments, CancellationToken, ValueTask> run) {
        Commands[name] = async (json, cancellationToken) => {
            await run(Read(json, arguments), cancellationToken).ConfigureAwait(false);
            return null;
        };
        return this;
    }

    /// <summary>
    /// Sets what answers the client call <paramref name="name"/>, a question somebody at the server waits for. It is asked over a
    /// link only, also while a command runs, so <paramref name="answer"/> shares nothing with one unguarded. What it throws is the
    /// error the caller reads. It is cancelled when the link ends.
    /// </summary>
    public DeviceClientOptions OnCall<TArguments, TResult>(string name, JsonTypeInfo<TArguments> arguments,
        JsonTypeInfo<TResult> result, Func<TArguments, CancellationToken, ValueTask<TResult>> answer) {
        Calls[name] = async (json, cancellationToken) => JsonSerializer.SerializeToElement(
            await answer(Read(json, arguments), cancellationToken).ConfigureAwait(false), result);
        return this;
    }

    /// <summary>Sets what does the client call <paramref name="name"/>, which answers only that it was done.</summary>
    public DeviceClientOptions OnCall<TArguments>(string name, JsonTypeInfo<TArguments> arguments,
        Func<TArguments, CancellationToken, ValueTask> answer) {
        Calls[name] = async (json, cancellationToken) => {
            await answer(Read(json, arguments), cancellationToken).ConfigureAwait(false);
            return null;
        };
        return this;
    }

    /// <summary>
    /// Sets how a release is installed. It is checked before <paramref name="install"/> gets it. Store the image and restart with
    /// it; keep the software before until a hello of the new one was answered, and go back to it when none is. What
    /// <paramref name="install"/> throws is reported as the reason why the update failed. Without this call the device ignores
    /// releases.
    /// </summary>
    public DeviceClientOptions OnUpdate(DeviceClientSoftware software, Func<DeviceClientUpdate, CancellationToken, ValueTask> install) {
        ArgumentNullException.ThrowIfNull(software);
        ArgumentNullException.ThrowIfNull(install);
        if (software.PublicKeys.Count == 0) throw new ArgumentException("A release is checked with a public key.", nameof(software));
        if (software.PublicKeys.Select(DeviceReleaseKeys.ProblemOf).FirstOrDefault(static problem => problem is not null) is { } problem)
            throw new ArgumentException($"A public key cannot be used: {problem}.", nameof(software));
        (Software, Install) = (software, install);
        return this;
    }

    /// <summary>Sets how the device is now, which each regular report says.</summary>
    public DeviceClientOptions WithStatus<TStatus>(JsonTypeInfo<TStatus> type, Func<TStatus> read) {
        Status = () => JsonSerializer.SerializeToElement(read(), type);
        return this;
    }

    private static T Read<T>(JsonElement json, JsonTypeInfo<T> type) {
        return json.Deserialize(type) ?? throw new JsonException("null is not expected here.");
    }
}

/// <summary>What a device says of itself, all of it optional.</summary>
public sealed record DeviceClientReport {
    /// <summary>Its whole status; the client's <see cref="DeviceClientOptions.WithStatus{TStatus}"/> unless set.</summary>
    public JsonElement? Status { get; init; }

    /// <summary>What happened to it.</summary>
    public IReadOnlyList<DeviceClientEntry> Entries { get; init; } = [];
}

/// <summary>Something that happened to the device, for its history.</summary>
public sealed record DeviceClientEntry {
    /// <summary>What happened, in the application's words, for example <c>valve.stuck</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>A sentence for people.</summary>
    public string? Message { get; init; }

    /// <summary>Details, any JSON.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>A name of its own, so that an entry that is sent twice is stored once.</summary>
    public string? Key { get; init; }
}

/// <summary>Why <see cref="DeviceClient.RunAsync"/> ended by itself. None of them gets better by trying again.</summary>
public enum DeviceClientEnd {
    /// <summary>Another device signed in with the same credential, or this one from another process.</summary>
    Replaced,

    /// <summary>The server knows no device with this token: pair it again.</summary>
    Unknown,

    /// <summary>The device is blocked.</summary>
    Blocked
}

/// <summary>The server could not be reached, or refused the device before it read a message.</summary>
public sealed class DeviceClientException : Exception {
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="status">The HTTP status, when the server answered one.</param>
    /// <param name="retryAfter">When the server asked to come back.</param>
    /// <param name="innerException">The cause.</param>
    public DeviceClientException(string message, int? status = null, TimeSpan? retryAfter = null,
        Exception? innerException = null) : base(message, innerException) {
        Status = status;
        RetryAfter = retryAfter;
    }

    /// <summary>The HTTP status: <c>401</c> for a token no device has, <c>403</c> for a device that is blocked.</summary>
    public int? Status { get; }

    /// <summary>When the server asked to come back.</summary>
    public TimeSpan? RetryAfter { get; }
}
