using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Device commands as messages of the queue (ADR-0291): a command is a message with the same id whose consumer, the device, is
/// outside the application. The queue says which one is next, gives it out and ends what is over; the row of
/// <c>elarion_device_commands</c> is the record of what became of it.
/// </summary>
internal static class DeviceCommandMessages {
    /// <summary>The name of the messages and of their queue.</summary>
    public const string Name = "devices.command";

    /// <summary>The consumer every node knows. The record keeps the outcome, so nothing of a message stays.</summary>
    public static readonly QueueHandlerDescriptor Consumer = new() {
        Name = Name, Outside = true, InOrder = true, ContinueAfterFailure = true, KeepDead = false,
        // A device that did not report may have done it, so nobody sends it again.
        MaxAttempts = 1, RunsAgainWhenLost = false,
        EndedAsync = static (services, end, ct) => services.GetRequiredService<PostgreSqlDeviceOpenWorkStore>().EndedAsync(end, ct)
    };

    /// <summary>The key of a device's messages: its commands go out one after the other.</summary>
    public static string KeyOf(string deviceId) {
        return "device:" + deviceId;
    }

    /// <summary>The message of a command.</summary>
    public static StoredMessage Of(DeviceCommandEntry command) {
        return new StoredMessage {
            Id = command.Id, Name = Name, Body = "{}", Key = KeyOf(command.DeviceId), InOrder = true, ContinueAfterFailure = true,
            // The sender may be in the system scope.
            TenantId = command.TenantId, DueAt = command.CreatedAt,
            // A message may begin until just before it expires, a command up to and with this moment.
            ExpiresAt = command.SendableUntil + TimeSpan.FromMicroseconds(1)
        };
    }

    /// <summary>What the end of a message is for its command, when the device reported none.</summary>
    public static DeviceCommandState StateOf(MessageOutcome outcome) {
        return outcome switch {
            MessageOutcome.Done => DeviceCommandState.Succeeded,
            MessageOutcome.Dead => DeviceCommandState.Failed,
            MessageOutcome.Cancelled => DeviceCommandState.Cancelled,
            _ => DeviceCommandState.Expired
        };
    }
}
