using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Messaging;
using Elarion.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Elarion.StoreLoop;

namespace Elarion.ClientCommands;

/// <summary>The commands of <see cref="IClientCommands"/>.</summary>
internal sealed class ClientCommandLayer(ClientCommandWakes wakes) : ICommandLayer {
    /// <summary>The name of the messages and of their queue.</summary>
    public const string QueueName = "clients.command";

    /// <inheritdoc />
    public string Queue => QueueName;

    /// <inheritdoc />
    public string KeyOf(string principalId) {
        return "client:" + principalId;
    }

    /// <summary>
    /// What a hint calls a principal. A hint reaches nodes and not stores, so it names the store of the scope; the length keeps one with
    /// a slash apart from every other.
    /// </summary>
    public static string HintOf(string? store, string principalId) {
        return store is null
            ? $"-/{principalId}"
            : string.Create(CultureInfo.InvariantCulture, $"{store.Length}:{store}/{principalId}");
    }

    /// <inheritdoc />
    public void Changed(IServiceProvider services, ISqlSession? session, LedgerCommand command, bool wakesNext) {
        var ended = command.IsOpen ? null : command;
        var hint = wakesNext ? HintOf(StoreOfScope.KeyOf(services), command.PrincipalId) : null;
        if (session?.CurrentTransaction is not null)
            services.GetRequiredService<ClientCommandNotice>().AfterCommit((ISqlSessionEnlistment)session, hint, ended);
        else {
            if (ended is not null) ClientCommandTelemetry.RecordEnded(ended);
            if (hint is not null) AmbientCommit.WakeNow((wakes, hint), static who => who.wakes.Send(who.hint));
        }
    }

    /// <inheritdoc />
    public ValueTask EndedAsync(IServiceProvider services, LedgerCommand command, CancellationToken cancellationToken) {
        // Without a consumer registered anywhere there is no bus.
        return services.GetService<IIntegrationEventBus>() is { } bus
            ? bus.PublishAsync(new ClientCommandEnded {
                CommandId = command.Id, PrincipalId = command.PrincipalId, Name = command.Name, State = command.State,
                Result = command.Result is null ? null : JsonElement.Parse(command.Result), Error = command.Error,
                EndedAt = command.EndedAt!.Value
            }, cancellationToken)
            : ValueTask.CompletedTask;
    }
}
