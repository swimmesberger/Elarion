using System.Runtime.CompilerServices;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.ClientCommands.PostgreSql;

/// <summary>
/// The commands of a layer on the scope's session (ADR-0293): part of the caller's unit of work, or committed by each call.
/// </summary>
/// <remarks>
/// A command is a record here and a message of the queue with the same id (ADR-0291). Each change goes to the message first,
/// then to the record, in one transaction: the queue ends messages in that order too, so the two never wait for each other.
/// </remarks>
internal sealed class PostgreSqlCommandLedger<TLayer>(
    TLayer layer,
    ISqlSession session,
    IQueueStore queue,
    TimeProvider time,
    IServiceProvider services) : ICommandLedger<TLayer> where TLayer : class, ICommandLayer {
    // Another reader may send a command between two looks at it.
    private const int Attempts = 10;

    // What one statement deletes, so that none holds its locks for long.
    private const int PurgeBatch = 5000;

    // What the client said of the command whose message this scope is ending.
    private Reported? _reported;

    // The command this scope ended last: whoever ends a message through the queue gets its record from here.
    private LedgerCommand? _ended;

    /// <summary>The consumer every node knows. The record keeps the outcome, so nothing of a message stays.</summary>
    public static QueueHandlerDescriptor Consumer(string queueName) {
        return new QueueHandlerDescriptor {
            Name = queueName, Outside = true, InOrder = true, ContinueAfterFailure = true, KeepDead = false,
            // A client that did not report may have done it, so nobody sends it again.
            MaxAttempts = 1, RunsAgainWhenLost = false,
            EndedAsync = static (services, end, ct) =>
                services.GetRequiredService<PostgreSqlCommandLedger<TLayer>>().EndedAsync(end, ct)
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LedgerNames> CountAsync([EnumeratorCancellation] CancellationToken cancellationToken) {
        var rows = await session.QueryAsync<ClientCommandNames>(
                $"""
                 SELECT label, name, count(CASE WHEN state < 3 THEN 1 END) AS open, count(CASE WHEN state >= 3 THEN 1 END) AS ended
                 FROM {ClientCommandRow.Table} WHERE queue = {layer.Queue} GROUP BY label, name ORDER BY label, name
                 """, cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in rows) yield return new LedgerNames(row.Label, row.Name, row.Open, row.Ended);
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddAsync(LedgerCommand command, bool replace, CancellationToken cancellationToken) {
        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        // Those it replaces make room for it. Several callers at the same moment can exceed the limit by their number; it keeps
        // a table from filling, no more.
        var row = await session.QueryFirstOrDefaultAsync<ClientCommandRow>(
                $"""
                 INSERT INTO {ClientCommandRow.Table}
                     (id, queue, principal_id, tenant_id, label, name, arguments, state, runs_for, created_at, expires_at)
                 SELECT {command.Id}, {layer.Queue}, {command.Principal.Id}, {command.Principal.TenantId}, {command.Label},
                     {command.Name}, {command.Arguments}::json, 0, {command.RunsFor}, {command.CreatedAt}, {command.ExpiresAt}
                 WHERE (SELECT count(*) FROM {ClientCommandRow.Table} WHERE {IsOf(command.Principal)} AND state < 3
                         AND NOT ({replace} AND name = {command.Name} AND state = 0))
                     < {ClientCommandLimits.MaxOpen}
                 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return false;

        await queue.EnqueueAsync(MessageOf(command), cancellationToken).ConfigureAwait(false);
        if (replace) {
            // After the send, which waited for every other one to this principal: what those added is among them.
            var replaced = await session.QueryValuesAsync<Guid>(
                    $"""
                     SELECT id FROM {ClientCommandRow.Table}
                     WHERE {IsOf(command.Principal)} AND name = {command.Name} AND state = 0 AND id <> {command.Id} ORDER BY seq
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in replaced) await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false);
        }

        layer.Changed(services, session, row.ToCommand(), wakesNext: true);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<LedgerCommand?> FindAsync(Guid id, CancellationToken cancellationToken) {
        return (await session.QueryFirstOrDefaultAsync<ClientCommandRow>(
                $"{ClientCommandRow.Select} WHERE id = {id} AND queue = {layer.Queue}", cancellationToken)
            .ConfigureAwait(false))?.ToCommand();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<LedgerCommand>> ListAsync(string principalId, string? tenantId, long? before, int limit,
        CancellationToken cancellationToken) {
        var end = before ?? long.MaxValue;
        var ofTenant = tenantId is null ? SqlStatement.Empty : new SqlStatement($" AND tenant_id = {tenantId}");
        var rows = await session.QueryAsync<ClientCommandRow>(
                $"""
                 {ClientCommandRow.Select}
                 WHERE queue = {layer.Queue} AND principal_id = {principalId}{ofTenant} AND seq < {end} ORDER BY seq DESC LIMIT {limit}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToCommand()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<LedgerCommand?> CancelAsync(Guid id, CancellationToken cancellationToken) {
        // The queue knows the message by its id alone, whoever's it is.
        if (await FindAsync(id, cancellationToken).ConfigureAwait(false) is not { State: ClientCommandState.Waiting }) return null;

        _ended = null;
        return await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false) == MessageChange.Made ? _ended : null;
    }

    /// <inheritdoc />
    public async ValueTask<NextCommand> TakeAsync(CommandPrincipal principal, DateTimeOffset now,
        CancellationToken cancellationToken) {
        return (await TakeAsync(principal, now, null, cancellationToken).ConfigureAwait(false)).Next;
    }

    /// <summary>
    /// The same, with a statement of the layer in the round trip that looks. It runs after the look at the commands, so that it
    /// sees whatever was committed before the command the look saw.
    /// </summary>
    /// <returns>
    /// What is next, and whether the look saw that command. If it did not, the command can be newer than what
    /// <paramref name="alongside"/> read.
    /// </returns>
    public async ValueTask<(NextCommand Next, bool WasSeen)> TakeAsync(CommandPrincipal principal, DateTimeOffset now,
        Action<SqlBatch>? alongside, CancellationToken cancellationToken) {
        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        // Two statements, so that the second one sees what whoever had the turn before did.
        var look = session.CreateBatch();
        look.Execute($"SELECT {Turn(principal)}");
        var open = look.QueryFirstOrDefault<ClientCommandRow>(
            $"""
             {ClientCommandRow.Select} WHERE {IsOf(principal)} AND state < 3 ORDER BY state = 0, seq LIMIT 1
             """);
        alongside?.Invoke(look);
        await look.RunAsync(cancellationToken).ConfigureAwait(false);
        // Where nothing is open the queue is not asked, since a send that commits now wakes whoever watches after this.
        var next = open.Value?.ToCommand() is { } has
            ? await NextAsync(principal, has, now, cancellationToken).ConfigureAwait(false)
            : default;
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (next, next.Command is null || next.Command.Id == open.Value?.Id);
    }

    private async ValueTask<NextCommand> NextAsync(CommandPrincipal principal, LedgerCommand open, DateTimeOffset now,
        CancellationToken cancellationToken) {
        if (open.State != ClientCommandState.Waiting && now < open.OverdueAt) return new NextCommand(open);

        if (await TakeNextAsync(principal, now, (open.Id, open.OverdueAt), cancellationToken).ConfigureAwait(false) is { } next)
            return new NextCommand(next);

        // No hint tells anybody of these two. A send in a transaction above read committed cannot see that nothing is before its
        // command, which is blocked until the queue finds it; and what a node sent whose clock is ahead is not due on this one yet.
        // Any other that waits is in a queue that is paused.
        return await queue.PeekAsync(layer.Queue, [layer.KeyOf(principal)], cancellationToken).ConfigureAwait(false) switch {
            [{ State: MessageState.Blocked }] => new NextCommand(null, now),
            [{ State: MessageState.Waiting } waiting] when waiting.DueAt > now => new NextCommand(null, waiting.DueAt),
            _ => default
        };
    }

    // In the turn of the principal. How long a command has is in its record alone, and the caller knows it of the one it expects.
    private async ValueTask<LedgerCommand?> TakeNextAsync(CommandPrincipal principal, DateTimeOffset now,
        (Guid Id, DateTimeOffset OverdueAt) expected, CancellationToken cancellationToken) {
        var (key, taker) = (layer.KeyOf(principal), layer.TakerOf(principal));
        var left = expected.OverdueAt - now;
        var options = new TakeOptions { Key = key, For = left > LedgerCommand.Grace ? left : LedgerCommand.Grace };
        while (await queue.TakeAsync(layer.Queue, taker, options, cancellationToken).ConfigureAwait(false) is [var message]) {
            var sent = await session.QueryFirstOrDefaultAsync<ClientCommandRow>(
                    $"""
                     UPDATE {ClientCommandRow.Table} SET state = 1, sent_at = {now}
                     WHERE id = {message.Id} AND queue = {layer.Queue} AND state = 0 RETURNING *
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (sent is null) {
                // Its record is gone, so there is nothing to send.
                await queue.EndTakenAsync(message.Id, taker, ct: cancellationToken).ConfigureAwait(false);
                continue;
            }

            var command = sent.ToCommand();
            if (command.Id != expected.Id)
                await queue.ExtendAsync(command.Id, taker, command.OverdueAt - now, cancellationToken).ConfigureAwait(false);
            layer.Changed(services, session, command, wakesNext: false);
            return command;
        }

        var taken = await queue.ListTakenAsync(layer.Queue, taker, key, cancellationToken).ConfigureAwait(false);
        return taken is [var one, ..] ? await FindAsync(one.Id, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <inheritdoc />
    public async ValueTask<LedgerCommand?> RunAsync(Guid id, CommandPrincipal principal, DateTimeOffset now,
        CancellationToken cancellationToken) {
        var command = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (command is not { State: ClientCommandState.Waiting or ClientCommandState.Sent } || command.Principal != principal)
            return null;

        await using var own = await BeginOwnAsync(cancellationToken).ConfigureAwait(false);
        var running = await RunAsync(command, now, cancellationToken).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return running;
    }

    private async ValueTask<LedgerCommand?> RunAsync(LedgerCommand command, DateTimeOffset now, CancellationToken cancellationToken) {
        var (id, principal) = (command.Id, command.Principal);
        // What sent it was rolled back, and the client has it all the same.
        if (command.State == ClientCommandState.Waiting) {
            await session.ExecuteAsync($"SELECT {Turn(principal)}", cancellationToken).ConfigureAwait(false);
            if ((await TakeNextAsync(principal, now, (id, command.OverdueAt), cancellationToken).ConfigureAwait(false))?.Id != id)
                return null;
        }

        var has = command.RunsFor + LedgerCommand.Grace;
        if (!(await queue.ExtendAsync(id, layer.TakerOf(principal), has, cancellationToken).ConfigureAwait(false)).IsSuccess) return null;

        var row = await session.QueryFirstOrDefaultAsync<ClientCommandRow>(
                $"""
                 UPDATE {ClientCommandRow.Table} SET state = 2, expires_at = {now} + runs_for
                 WHERE id = {id} AND queue = {layer.Queue} AND state = 1 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return null;

        var running = row.ToCommand();
        layer.Changed(services, session, running, wakesNext: false);
        return running;
    }

    /// <inheritdoc />
    public async ValueTask<LedgerCommand?> EndAsync(Guid id, CommandPrincipal principal, ClientCommandState state, string? result,
        string? error, DateTimeOffset now, CancellationToken cancellationToken) {
        _reported = new Reported(id, state, result, error, now);
        _ended = null;
        try {
            var failure = state == ClientCommandState.Failed ? ClientCommandErrors.Unsuccessful(state, error) : null;
            for (var attempt = 0; attempt < Attempts; attempt++) {
                if ((await queue.EndTakenAsync(id, layer.TakerOf(principal), failure, cancellationToken).ConfigureAwait(false)).IsSuccess)
                    return _ended;

                // What sent it was rolled back, and the client did it all the same: the message goes, the outcome counts.
                var command = await FindAsync(id, cancellationToken).ConfigureAwait(false);
                if (command is not { State: ClientCommandState.Waiting } || command.Principal != principal) return null;
                if (await queue.CancelWaitingAsync(id, cancellationToken).ConfigureAwait(false) != MessageChange.Running)
                    return _ended;
            }

            return null;
        }
        finally {
            _reported = null;
        }
    }

    /// <summary>
    /// Writes to the record how the message of a command ended, in the transaction that ends it, and tells who wants to know.
    /// </summary>
    public async ValueTask EndedAsync(MessageEnd end, CancellationToken cancellationToken) {
        var outcome = _reported is { } reported && reported.Id == end.Id
            ? reported
            : new Reported(end.Id, StateOf(end.Outcome), null, null, CommandTimes.Now(time));
        var row = await session.QueryFirstOrDefaultAsync<ClientCommandRow>(
                $"""
                 UPDATE {ClientCommandRow.Table}
                 SET state = {(short)outcome.State}, result = {outcome.Result}::json, error = {outcome.Error}, ended_at = {outcome.At}
                 WHERE id = {end.Id} AND queue = {layer.Queue} AND state < 3 RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        var ended = _ended = row.ToCommand();
        await layer.EndedAsync(services, ended, cancellationToken).ConfigureAwait(false);
        layer.Changed(services, session, ended, wakesNext: true);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<CommandPrincipal, Guid>> PeekAsync(IReadOnlyCollection<CommandPrincipal> principals,
        CancellationToken cancellationToken) {
        var byKey = principals.Distinct().ToDictionary(layer.KeyOf, StringComparer.Ordinal);
        var next = await queue.PeekAsync(layer.Queue, byKey.Keys, cancellationToken).ConfigureAwait(false);
        return next.ToDictionary(message => byKey[message.Key!], static message => message.Id);
    }

    /// <inheritdoc />
    public async ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        int deleted;
        do
            deleted = await session.ExecuteAsync(
                    $"""
                     DELETE FROM {ClientCommandRow.Table} WHERE id IN (
                         SELECT id FROM {ClientCommandRow.Table} WHERE queue = {layer.Queue} AND state >= 3 AND ended_at < {before}
                         LIMIT {PurgeBatch} FOR UPDATE SKIP LOCKED)
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        while (deleted == PurgeBatch);
    }

    // Never the label of the caller, for which no tenant means every one (FR-012).
    private SqlStatement IsOf(CommandPrincipal principal) {
        // Not IS NOT DISTINCT FROM, for which PostgreSQL uses no index.
        var ofTenant = principal.TenantId is { } tenant ? new SqlStatement($"tenant_id = {tenant}") : new SqlStatement($"tenant_id IS NULL");
        return new SqlStatement(
            $"queue = {layer.Queue} AND principal_id = {principal.Id} AND {ofTenant}");
    }

    // The queue gives a message to one taker and tells the others nothing; they wait here, so that all get the same command.
    private SqlStatement Turn(CommandPrincipal principal) {
        var turn = "elarion.commands:" + layer.KeyOf(principal);
        return new SqlStatement($"pg_advisory_xact_lock(hashtextextended({turn}, 0))");
    }

    private StoredMessage MessageOf(LedgerCommand command) {
        return new StoredMessage {
            Id = command.Id, Name = layer.Queue, Body = "{}", Key = layer.KeyOf(command.Principal), InOrder = true,
            ContinueAfterFailure = true,
            // Whichever scope the caller of the ledger is in.
            TenantId = command.Principal.TenantId, DueAt = command.CreatedAt,
            // A message may begin until just before it expires, a command up to and with this moment.
            ExpiresAt = command.SendableUntil + TimeSpan.FromMicroseconds(1)
        };
    }

    // What the end of a message is for its command, when the client reported none.
    private static ClientCommandState StateOf(MessageOutcome outcome) {
        return outcome switch {
            MessageOutcome.Done => ClientCommandState.Succeeded,
            MessageOutcome.Dead => ClientCommandState.Failed,
            MessageOutcome.Cancelled => ClientCommandState.Cancelled,
            _ => ClientCommandState.Expired
        };
    }

    private async ValueTask<IUnitOfWorkScope?> BeginOwnAsync(CancellationToken cancellationToken) {
        return session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, cancellationToken)
                .ConfigureAwait(false)
            : null;
    }

    private sealed record Reported(Guid Id, ClientCommandState State, string? Result, string? Error, DateTimeOffset At);
}
