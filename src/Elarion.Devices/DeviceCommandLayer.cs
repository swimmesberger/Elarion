using System.Text.Json;
using Elarion.Abstractions.Messaging;
using Elarion.ClientCommands;
using Elarion.Devices.PostgreSql;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices;

/// <summary>
/// The commands of <see cref="IDeviceCommands"/> on the ledger of client commands (spec 0144, ADR-0293). The principal of one is the
/// device, in the tenant it is registered in, and its label is the device's kind.
/// </summary>
internal sealed class DeviceCommandLayer(DeviceChangeFeed feed, DeviceLinkWakes wakes) : ICommandLayer {
    /// <summary>The name of the messages and of their queue.</summary>
    public const string QueueName = "devices.command";

    /// <inheritdoc />
    public string Queue => QueueName;

    /// <summary>The key of a device's messages. The registry has each id once, whatever the tenant.</summary>
    public string KeyOf(CommandPrincipal principal) {
        return "device:" + principal.Id;
    }

    /// <inheritdoc />
    public string TakerOf(CommandPrincipal principal) {
        return principal.Id;
    }

    /// <inheritdoc />
    public void Changed(IServiceProvider services, ISqlSession? session, LedgerCommand command, bool wakesNext) {
        var (deviceId, tenantId) = command.Principal;
        var change = DeviceChange.OfWork(deviceId, tenantId);
        if (session is null) {
            feed.Changed(change);
            if (wakesNext) wakes.Wake(deviceId);
            return;
        }

        var notice = services.GetRequiredService<DeviceOpenWorkNotice>();
        notice.Announce(session, change);
        if (wakesNext) notice.Wake(session, deviceId);
    }

    /// <inheritdoc />
    public ValueTask EndedAsync(IServiceProvider services, LedgerCommand command, CancellationToken cancellationToken) {
        // Without a consumer registered anywhere there is no bus.
        return services.GetService<IIntegrationEventBus>() is { } bus
            ? bus.PublishAsync(new DeviceCommandEnded {
                CommandId = command.Id, DeviceId = command.Principal.Id, Kind = command.Label!, Name = command.Name,
                State = command.State, Result = command.Result is null ? null : JsonElement.Parse(command.Result),
                Error = command.Error, EndedAt = command.EndedAt!.Value
            }, cancellationToken)
            : ValueTask.CompletedTask;
    }
}

/// <summary>A device as the ledger knows it, and a command as devices show it.</summary>
internal static class DeviceCommandMapping {
    extension(DeviceIdentity device) {
        public CommandPrincipal ToPrincipal() => new(device.Id, device.TenantId);
    }

    extension(LedgerCommand command) {
        public SentDeviceCommand ToDeviceCommand() {
            return new SentDeviceCommand {
                Id = command.Id, DeviceId = command.Principal.Id, Name = command.Name, State = command.State,
                Arguments = JsonElement.Parse(command.Arguments), CreatedAt = command.CreatedAt, ExpiresAt = command.ExpiresAt,
                SentAt = command.SentAt, EndedAt = command.EndedAt,
                Result = command.Result is null ? null : JsonElement.Parse(command.Result), Error = command.Error
            };
        }
    }
}
