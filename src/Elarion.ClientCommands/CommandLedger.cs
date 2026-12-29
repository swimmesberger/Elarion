using System.ComponentModel;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Sql;

namespace Elarion.ClientCommands;

/// <summary>Whom a command is for: a principal in a tenant, or one in no tenant. The same id in two tenants is two principals.</summary>
/// <param name="Id">The principal's id.</param>
/// <param name="TenantId">Its tenant, or <see langword="null"/>.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct CommandPrincipal(string Id, string? TenantId);

/// <summary>A command as a ledger keeps it: the row of <c>elarion_client_commands</c>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record LedgerCommand {
    /// <summary>What a command that was sent gets on top of its time, for an outcome that is under way.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    /// <summary>The id, which is its message's too.</summary>
    public required Guid Id { get; init; }

    /// <summary>The order of the commands of a principal; the ledger sets it.</summary>
    public long Seq { get; init; }

    /// <summary>Whom it is for.</summary>
    public required CommandPrincipal Principal { get; init; }

    /// <summary>What the layer notes of the command for itself.</summary>
    public string? Label { get; init; }

    /// <summary>The name the client knows it by.</summary>
    public required string Name { get; init; }

    /// <summary>The arguments, as JSON.</summary>
    public required string Arguments { get; init; }

    /// <summary>Where it stands.</summary>
    public required ClientCommandState State { get; init; }

    /// <summary>For how long it may run.</summary>
    public required TimeSpan RunsFor { get; init; }

    /// <summary>When it was given.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Until when it may start; from then on, until when it may run.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the client got it first.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>What the client answered, as JSON.</summary>
    public string? Result { get; init; }

    /// <summary>What the client said went wrong.</summary>
    public string? Error { get; init; }

    /// <summary>Whether it did not end.</summary>
    public bool IsOpen => State is ClientCommandState.Waiting or ClientCommandState.Sent or ClientCommandState.Running;

    /// <summary>Until when a waiting one may be sent: a client may be told in whole seconds how long it may still start it.</summary>
    public DateTimeOffset SendableUntil => ExpiresAt - TimeSpan.FromSeconds(1);

    /// <summary>When it ends as expired once it was sent, unless the client ends it before.</summary>
    public DateTimeOffset OverdueAt => ExpiresAt + Grace;

    /// <summary>The command as the client gets it.</summary>
    public ClientCommandToRun ToRun() {
        return new ClientCommandToRun {
            Id = Id, Name = Name, Arguments = JsonElement.Parse(Arguments), ExpiresAt = ExpiresAt, RunsFor = RunsFor
        };
    }
}

/// <summary>
/// The command a principal has, or none.
/// </summary>
/// <param name="Command">The command, or <see langword="null"/>.</param>
/// <param name="ComesAt">When to look again for one that will be the next without another change, so that nothing tells of it; a time
/// that is past means soon.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct NextCommand(LedgerCommand? Command, DateTimeOffset? ComesAt = null);

/// <summary>
/// Whose commands a ledger keeps. Each layer has a queue, and no statement of a ledger reads or changes a command of another
/// layer (ADR-0293). For a package with clients of a kind of its own, as devices are; an application sends commands with
/// <see cref="IClientCommands"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ICommandLayer {
    /// <summary>The name of the messages and of their queue, and the mark of the layer's records.</summary>
    string Queue { get; }

    /// <summary>The key of a principal's messages, which go out one after the other; no two principals share one.</summary>
    string KeyOf(CommandPrincipal principal);

    /// <summary>The name a principal takes messages by, which an operator of the queue reads; no two principals share one.</summary>
    string TakerOf(CommandPrincipal principal) {
        return KeyOf(principal);
    }

    /// <summary>
    /// A command was added, sent, begun or ended, in the transaction of <paramref name="session"/> if one is open.
    /// </summary>
    /// <param name="services">The scope.</param>
    /// <param name="session">The session, or null for a ledger in memory.</param>
    /// <param name="command">The command as it is now.</param>
    /// <param name="wakesNext">Whether another command may be the next one now.</param>
    void Changed(IServiceProvider services, ISqlSession? session, LedgerCommand command, bool wakesNext);

    /// <summary>A command ended; publishes its event in the open transaction. A ledger in memory does not call it.</summary>
    ValueTask EndedAsync(IServiceProvider services, LedgerCommand command, CancellationToken cancellationToken);
}

/// <summary>
/// The rules of a command, whoever serves the client: which one is next, when it is over, how it ends. It works in the
/// caller's unit of work, and in the store and the tenant of the scope, which is the principal's.
/// </summary>
/// <typeparam name="TLayer">Whose commands.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ICommandLedger<TLayer> where TLayer : class, ICommandLayer {
    /// <summary>
    /// Adds a command, after it cancelled the waiting ones of its name if <paramref name="replace"/>; false when
    /// <see cref="ClientCommandLimits.MaxOpen"/> are open.
    /// </summary>
    ValueTask<bool> AddAsync(LedgerCommand command, bool replace, CancellationToken cancellationToken);

    /// <summary>Reads a command of the layer, or null.</summary>
    ValueTask<LedgerCommand?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads commands of an id, the newest first: in one tenant, or in all when it is null.</summary>
    ValueTask<IReadOnlyList<LedgerCommand>> ListAsync(string principalId, string? tenantId, long? before, int limit,
        CancellationToken cancellationToken);

    /// <summary>Cancels a command that waits; answers null, and changes nothing, when it does not.</summary>
    ValueTask<LedgerCommand?> CancelAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Answers the command the principal has or else gives it the next one, after it ended what is over. Whoever asks at the
    /// same moment gets the same command. One whose time is over is answered until its grace is.
    /// </summary>
    ValueTask<NextCommand> TakeAsync(CommandPrincipal principal, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Notes that a command runs, once; from now on it has the time it may run. Null when that changed nothing.
    /// </summary>
    ValueTask<LedgerCommand?> RunAsync(Guid id, CommandPrincipal principal, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Ends an open command of the principal with the outcome it reported. Null, and nothing changes, for one that is not open or
    /// is somebody else's.
    /// </summary>
    ValueTask<LedgerCommand?> EndAsync(Guid id, CommandPrincipal principal, ClientCommandState state, string? result, string? error,
        DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The first open command of each principal that has one.</summary>
    ValueTask<IReadOnlyDictionary<CommandPrincipal, Guid>> PeekAsync(IReadOnlyCollection<CommandPrincipal> principals,
        CancellationToken cancellationToken);

    /// <summary>Deletes the commands that ended before a time.</summary>
    ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>The times commands are written with.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CommandTimes {
    /// <summary>Whole microseconds, as PostgreSQL stores it, so that what a call answers is what a later one reads.</summary>
    public static DateTimeOffset Now(TimeProvider time) {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
