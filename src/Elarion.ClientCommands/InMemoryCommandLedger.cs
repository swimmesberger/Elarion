using Elarion.Abstractions.Connections;

namespace Elarion.ClientCommands;

/// <summary>
/// The commands of a layer in memory, for tests. It is in no unit of work, publishes no integration event, and a command whose
/// time is over ends when somebody next asks for any.
/// </summary>
internal sealed class InMemoryCommandLedger<TLayer>(TLayer layer, TimeProvider time, IServiceProvider services)
    : ICommandLedger<TLayer> where TLayer : class, ICommandLayer {
    private readonly Dictionary<Guid, LedgerCommand> _commands = [];
    private readonly Lock _lock = new();
    private long _lastSeq;

    public ValueTask<bool> AddAsync(LedgerCommand command, bool replace, CancellationToken cancellationToken) {
        EndOverdue();
        LedgerCommand[] cancelled;
        lock (_lock) {
            var open = _commands.Values.Where(other => other.Principal == command.Principal && other.IsOpen).ToArray();
            cancelled = [
                .. open.Where(other => replace && other.State == ClientCommandState.Waiting && other.Name == command.Name)
                    .Select(other => other with { State = ClientCommandState.Cancelled, EndedAt = command.CreatedAt })
            ];
            if (open.Length - cancelled.Length >= ClientCommandLimits.MaxOpen) return ValueTask.FromResult(false);
            foreach (var other in cancelled) _commands[other.Id] = other;
            _commands[command.Id] = command = command with { Seq = ++_lastSeq };
        }

        foreach (var other in cancelled) layer.Changed(services, null, other, wakesNext: true);
        layer.Changed(services, null, command, wakesNext: true);
        return ValueTask.FromResult(true);
    }

    public ValueTask<LedgerCommand?> FindAsync(Guid id, CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock) return ValueTask.FromResult(_commands.GetValueOrDefault(id));
    }

    public ValueTask<IReadOnlyList<LedgerCommand>> ListAsync(string principalId, string? tenantId, long? before, int limit,
        CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            return ValueTask.FromResult<IReadOnlyList<LedgerCommand>>(_commands.Values
                .Where(command => command.Principal.Id == principalId && (tenantId is null || command.Principal.TenantId == tenantId)
                                                                      && (before is null || command.Seq < before))
                .OrderByDescending(static command => command.Seq).Take(limit).ToArray());
    }

    public ValueTask<LedgerCommand?> CancelAsync(Guid id, CancellationToken cancellationToken) {
        EndOverdue();
        return ValueTask.FromResult(Change(id, static command => command.State == ClientCommandState.Waiting,
            command => command with { State = ClientCommandState.Cancelled, EndedAt = CommandTimes.Now(time) }));
    }

    public ValueTask<NextCommand> TakeAsync(CommandPrincipal principal, DateTimeOffset now, CancellationToken cancellationToken) {
        EndOverdue();
        LedgerCommand? next;
        lock (_lock) {
            next = Next(principal);
            if (next is not { State: ClientCommandState.Waiting }) return ValueTask.FromResult(new NextCommand(next));
            _commands[next.Id] = next = next with { State = ClientCommandState.Sent, SentAt = now };
        }

        layer.Changed(services, null, next, wakesNext: false);
        return ValueTask.FromResult(new NextCommand(next));
    }

    public ValueTask<LedgerCommand?> RunAsync(Guid id, CommandPrincipal principal, DateTimeOffset now,
        CancellationToken cancellationToken) {
        EndOverdue();
        return ValueTask.FromResult(Change(id,
            command => command.State is ClientCommandState.Waiting or ClientCommandState.Sent && command.Principal == principal,
            command => command with {
                State = ClientCommandState.Running, SentAt = command.SentAt ?? now, ExpiresAt = now + command.RunsFor
            }));
    }

    public ValueTask<LedgerCommand?> EndAsync(Guid id, CommandPrincipal principal, ClientCommandState state, string? result,
        string? error, DateTimeOffset now, CancellationToken cancellationToken) {
        EndOverdue();
        return ValueTask.FromResult(Change(id, command => command.IsOpen && command.Principal == principal,
            command => command with { State = state, Result = result, Error = error, EndedAt = now }));
    }

    public ValueTask<IReadOnlyDictionary<CommandPrincipal, Guid>> PeekAsync(IReadOnlyCollection<CommandPrincipal> principals,
        CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            return ValueTask.FromResult<IReadOnlyDictionary<CommandPrincipal, Guid>>(principals.Distinct().Select(Next)
                .OfType<LedgerCommand>().ToDictionary(static command => command.Principal, static command => command.Id));
    }

    public ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            foreach (var command in _commands.Values.Where(command => command.EndedAt < before).ToArray())
                _commands.Remove(command.Id);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<LedgerNames> CountAsync(CancellationToken cancellationToken) {
        lock (_lock)
            return _commands.Values.GroupBy(static command => (command.Label, command.Name))
                .Select(static commands => new LedgerNames(commands.Key.Label, commands.Key.Name,
                    commands.Count(static command => command.IsOpen), commands.Count(static command => !command.IsOpen)))
                .ToArray().ToAsyncEnumerable();
    }

    private void EndOverdue() {
        var now = CommandTimes.Now(time);
        Guid[] overdue;
        lock (_lock) overdue = [.. _commands.Values.Where(IsOverdue).Select(static command => command.Id)];
        foreach (var id in overdue)
            Change(id, IsOverdue, command => command with { State = ClientCommandState.Expired, EndedAt = now });

        bool IsOverdue(LedgerCommand command) {
            return command.State == ClientCommandState.Waiting ? now > command.SendableUntil : command.IsOpen && now >= command.OverdueAt;
        }
    }

    private LedgerCommand? Change(Guid id, Func<LedgerCommand, bool> which, Func<LedgerCommand, LedgerCommand> change) {
        LedgerCommand? changed;
        lock (_lock) {
            changed = _commands.GetValueOrDefault(id);
            if (changed is null || !which(changed)) return null;
            _commands[id] = changed = change(changed);
        }

        layer.Changed(services, null, changed, wakesNext: !changed.IsOpen);
        return changed;
    }

    private LedgerCommand? Next(CommandPrincipal principal) {
        return _commands.Values.Where(command => command.Principal == principal && command.IsOpen)
            .OrderBy(static command => command.State == ClientCommandState.Waiting).ThenBy(static command => command.Seq)
            .FirstOrDefault();
    }
}
