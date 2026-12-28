using Elarion.Abstractions.Connections;
using Elarion.Sql;

namespace Elarion.ClientCommands.PostgreSql;

/// <summary>A command to a client, a row of <c>elarion_client_commands</c> (spec 0144).</summary>
[SqlRecord("elarion_client_commands")]
internal sealed partial record ClientCommandRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required long Seq { get; init; }

    /// <summary>Whose command it is: every statement names it (ADR-0293).</summary>
    public required string Queue { get; init; }

    public required string PrincipalId { get; init; }

    public string? TenantId { get; init; }

    public string? Label { get; init; }

    public required string Name { get; init; }

    public required string Arguments { get; init; }

    public required short State { get; init; }

    public required TimeSpan RunsFor { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? Result { get; init; }

    public string? Error { get; init; }

    /// <summary>The command the row holds.</summary>
    public LedgerCommand ToCommand() {
        return new LedgerCommand {
            Id = Id, Seq = Seq, Principal = new CommandPrincipal(PrincipalId, TenantId), Label = Label, Name = Name,
            Arguments = Arguments, State = (ClientCommandState)State, RunsFor = RunsFor, CreatedAt = CreatedAt, ExpiresAt = ExpiresAt,
            SentAt = SentAt, EndedAt = EndedAt, Result = Result, Error = Error
        };
    }
}

/// <summary>The commands of a name, those that ended apart.</summary>
[SqlRecord]
internal sealed partial record ClientCommandNames {
    public string? Label { get; init; }
    public required string Name { get; init; }
    public required long Open { get; init; }
    public required long Ended { get; init; }
}
