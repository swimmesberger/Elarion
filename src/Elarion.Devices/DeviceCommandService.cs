using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.ClientCommands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices;

/// <summary>The commands the application's modules declare.</summary>
internal sealed class DeviceCommandCatalog {
    private readonly FrozenDictionary<Type, DeviceCommandDescriptor> _byType;
    private readonly ILookup<string, string> _names;

    public DeviceCommandCatalog(IEnumerable<DeviceCommandDescriptor> declared) {
        var byType = new Dictionary<Type, DeviceCommandDescriptor>();
        var byName = new Dictionary<(string Kind, string Name), Type>();
        foreach (var command in declared) {
            byType[command.Type] = command;
            if (byName.TryGetValue((command.Kind, command.Name), out var other) && other != command.Type)
                throw new InvalidOperationException(
                    $"The device command '{command.Name}' of kind '{command.Kind}' is declared twice, by {other} and by "
                    + $"{command.Type}. Name one of them differently.");
            byName[(command.Kind, command.Name)] = command.Type;
        }

        _byType = byType.ToFrozenDictionary();
        _names = byName.Keys.ToLookup(static key => key.Kind, static key => key.Name, StringComparer.Ordinal);
    }

    /// <summary>The names of the commands of a kind, in order.</summary>
    public IReadOnlyList<string> NamesOf(string kind) {
        return [.. _names[kind].Order(StringComparer.Ordinal)];
    }

    public DeviceCommandDescriptor Get(Type type) {
        return _byType.GetValueOrDefault(type) ?? throw new InvalidOperationException(
            $"{type} is no declared device command of this host. Mark it [ClientCommand] in the namespace of a module that is "
            + "switched on.");
    }
}

/// <summary>The rules of <see cref="IDeviceCommands"/>.</summary>
internal sealed class DeviceCommandService(
    IDeviceStore devices,
    IDeviceOpenWorkStore store,
    ICommandLedger<DeviceCommandLayer> ledger,
    DeviceCommandCatalog catalog,
    TimeProvider time,
    IServiceProvider services) : IDeviceCommands {
    private IElarionJsonSerialization Json => services.GetRequiredService<IElarionJsonSerialization>();

    /// <inheritdoc />
    public async ValueTask<Result<Guid>> SendAsync(string deviceId, IDeviceCommand command,
        DeviceCommandOptions? options = null, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentNullException.ThrowIfNull(command);
        var declared = catalog.Get(command.GetType());
        var expires = options?.Expires ?? declared.Expires;
        ArgumentOutOfRangeException.ThrowIfLessThan(expires, ClientCommandLimits.ShortestExpiry, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expires, ClientCommandLimits.LongestExpiry, nameof(options));
        var arguments = JsonSerializer.Serialize(command, Json.GetTypeInfo(declared.Type));
        if (Encoding.UTF8.GetByteCount(arguments) > ClientCommandLimits.MaxBytes)
            throw new ArgumentException(
                $"The arguments of the device command '{declared.Name}' are larger than {ClientCommandLimits.MaxBytes} bytes of "
                + "JSON.", nameof(command));

        var device = await devices.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || !IsCallers(device.TenantId)) return DeviceErrors.NotFound;
        if (device.Kind != declared.Kind || !store.Serves(device.TenantId)) return DeviceErrors.CommandUnsupported;
        if (device.State != DeviceState.Active) return DeviceErrors.State(device.State);

        var now = DeviceTimes.Now(time);
        var entry = new LedgerCommand {
            Id = Guid.CreateVersion7(), Principal = new CommandPrincipal(deviceId, device.TenantId), Label = device.Kind,
            Name = declared.Name, Arguments = arguments, State = ClientCommandState.Waiting, RunsFor = declared.RunsFor,
            CreatedAt = now, ExpiresAt = now + expires
        };
        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        using var inTenant = TenantLabel.Enter(services, device.TenantId);
        return await ledger.AddAsync(entry, declared.Replace, cancellationToken).ConfigureAwait(false)
            ? entry.Id
            : DeviceErrors.CommandsFull;
    }

    /// <inheritdoc />
    public async ValueTask<SentDeviceCommand?> FindAsync(Guid commandId, CancellationToken cancellationToken = default) {
        return (await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false))?.ToDeviceCommand();
    }

    /// <inheritdoc />
    public async ValueTask<Result<TResult>> GetResultAsync<TResult>(Guid commandId,
        CancellationToken cancellationToken = default) {
        var command = await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false);
        if (command is null) return DeviceErrors.CommandNotFound;
        if (command.IsOpen) return DeviceErrors.CommandOpen;
        if (command.State != ClientCommandState.Succeeded)
            return DeviceErrors.CommandUnsuccessful(command.State, command.Error);

        return JsonSerializer.Deserialize(command.Result ?? "null", Json.GetTypeInfo<TResult>())
               ?? throw new JsonException($"The device answered the command '{command.Name}' without a result.");
    }

    /// <inheritdoc />
    public async ValueTask<DeviceCommandPage> ListAsync(string deviceId, ClientCommandQuery? query = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        query ??= new ClientCommandQuery();
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, ClientCommandQuery.MaxLimit);
        var device = await devices.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || !IsCallers(device.TenantId) || !store.Serves(device.TenantId))
            return new DeviceCommandPage { Items = [] };

        using var inTenant = TenantLabel.Enter(services, device.TenantId);
        var entries = await ledger.ListAsync(deviceId, device.TenantId, query.Before, query.Limit + 1, cancellationToken)
            .ConfigureAwait(false);
        return new DeviceCommandPage {
            Items = entries.Take(query.Limit).Select(static entry => entry.ToDeviceCommand()).ToArray(),
            Next = entries.Count > query.Limit ? entries[query.Limit - 1].Seq : null
        };
    }

    /// <inheritdoc />
    public async ValueTask<Result<SentDeviceCommand>> CancelAsync(Guid commandId,
        CancellationToken cancellationToken = default) {
        var command = await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false);
        if (command is null) return DeviceErrors.CommandNotFound;

        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        using var inTenant = TenantLabel.Enter(services, command.Principal.TenantId);
        var cancelled = await ledger.CancelAsync(commandId, cancellationToken).ConfigureAwait(false);
        return cancelled is null ? DeviceErrors.CommandSent : cancelled.ToDeviceCommand();
    }

    private async ValueTask<LedgerCommand?> FindEntryAsync(Guid commandId, CancellationToken cancellationToken) {
        var command = await ledger.FindAsync(commandId, cancellationToken).ConfigureAwait(false);
        return command is not null && IsCallers(command.Principal.TenantId) ? command : null;
    }

    private bool IsCallers(string? tenantId) {
        return TenantLabel.Read(services) is not { } tenant || tenantId == tenant;
    }
}
