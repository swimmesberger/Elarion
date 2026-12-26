using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Devices.Client;

/// <summary>What a device must still know after a restart. Keep it as it is: its members are the client's.</summary>
public sealed record DeviceClientState {
    /// <summary>The device's id, once it is paired.</summary>
    public string? DeviceId { get; init; }

    /// <summary>The token it signs in with. Whoever reads it is the device.</summary>
    public string? Token { get; init; }

    /// <summary>The token before, until the new one signed in once.</summary>
    public string? PreviousToken { get; init; }

    /// <summary>The token of a pairing whose answer did not arrive yet.</summary>
    public string? PairingToken { get; init; }

    /// <summary>The configuration version it runs with; 0 when it has none.</summary>
    public long ConfigurationVersion { get; init; }

    /// <summary>The last command it began.</summary>
    public DeviceClientCommand? LastCommand { get; init; }
}

/// <summary>A command the device began, and what became of it.</summary>
public sealed record DeviceClientCommand {
    /// <summary>Its id.</summary>
    public required string Id { get; init; }

    /// <summary>Whether it succeeded; null while nobody knows.</summary>
    public bool? Succeeded { get; init; }

    /// <summary>Its result.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed.</summary>
    public string? Error { get; init; }
}

/// <summary>Where a <see cref="DeviceClient"/> keeps its <see cref="DeviceClientState"/>.</summary>
/// <remarks>
/// A command that restarts the device is only answered when this survives the restart, and a device that forgets its token has
/// to be paired again.
/// </remarks>
public interface IDeviceClientMemory {
    /// <summary>Reads the state; an empty one when there is none.</summary>
    ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Stores the state. When it returns, the state must survive what the device can survive.</summary>
    ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken);
}

/// <summary>Keeps the state in a file, which holds the device's token: give nobody else access to its folder.</summary>
/// <param name="path">The file.</param>
public sealed class DeviceClientFile(string path) : IDeviceClientMemory {
    /// <inheritdoc />
    public async ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
        if (!File.Exists(path)) return new DeviceClientState();
        await using var file = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(file, DeviceClientStateJsonContext.Default.DeviceClientState,
            cancellationToken).ConfigureAwait(false) ?? new DeviceClientState();
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
        // Written beside it and moved, so that a loss of power leaves the old one or the new one.
        var next = path + ".new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(next, options)) {
            await JsonSerializer.SerializeAsync(file, state, DeviceClientStateJsonContext.Default.DeviceClientState,
                cancellationToken).ConfigureAwait(false);
            file.Flush(true);
        }

        File.Move(next, path, true);
    }
}

/// <summary>Keeps the state as long as the process lives.</summary>
internal sealed class DeviceClientProcessMemory : IDeviceClientMemory {
    private DeviceClientState _state = new();

    public ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
        return ValueTask.FromResult(_state);
    }

    public ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
        _state = state;
        return ValueTask.CompletedTask;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeviceClientState))]
internal sealed partial class DeviceClientStateJsonContext : JsonSerializerContext;
