using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Messaging;
using Elarion.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.ClientCommands;

/// <summary>The commands of <see cref="IClientCommands"/>.</summary>
internal sealed class ClientCommandLayer(ClientCommandWakes wakes) : ICommandLayer {
    /// <summary>The name of the messages and of their queue.</summary>
    public const string QueueName = "clients.command";

    /// <inheritdoc />
    public string Queue => QueueName;

    /// <inheritdoc />
    public string KeyOf(CommandPrincipal principal) {
        return Key(principal);
    }

    /// <summary>The key of a principal. The length of the tenant keeps one with a slash apart from every other.</summary>
    public static string Key(CommandPrincipal principal) {
        return principal.TenantId is { } tenant
            ? string.Create(CultureInfo.InvariantCulture, $"client:{tenant.Length}:{tenant}/{principal.Id}")
            : $"client:-/{principal.Id}";
    }

    /// <inheritdoc />
    public void Changed(IServiceProvider services, ISqlSession? session, LedgerCommand command, bool wakesNext) {
        var ended = command.IsOpen ? null : command;
        if (session?.CurrentTransaction is not null)
            services.GetRequiredService<ClientCommandNotice>().AfterCommit((ISqlSessionEnlistment)session, wakesNext ? Key(command.Principal) : null, ended);
        else {
            if (ended is not null) ClientCommandTelemetry.RecordEnded(ended);
            if (wakesNext) AmbientCommit.WakeNow((wakes, Key: Key(command.Principal)), static who => who.wakes.Send(who.Key));
        }
    }

    /// <inheritdoc />
    public ValueTask EndedAsync(IServiceProvider services, LedgerCommand command, CancellationToken cancellationToken) {
        // Without a consumer registered anywhere there is no bus.
        return services.GetService<IIntegrationEventBus>() is { } bus
            ? bus.PublishAsync(new ClientCommandEnded {
                CommandId = command.Id, PrincipalId = command.Principal.Id, Name = command.Name, State = command.State,
                Result = command.Result is null ? null : JsonElement.Parse(command.Result), Error = command.Error,
                EndedAt = command.EndedAt!.Value
            }, cancellationToken)
            : ValueTask.CompletedTask;
    }
}
