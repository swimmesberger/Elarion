using System.Collections.Concurrent;
using System.Threading.Channels;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents;

/// <summary>
/// The open turns of this node (ADR-0211): a turn runs while a run streams it, and when the run ends on interrupts the
/// turn is parked here until the next run's resume continues it. Turns are bounded per user
/// (<see cref="AgentsOptions.MaxTurnsPerUser"/>), cancelled when an interrupt expires, and cancelled when the host stops.
/// </summary>
/// <remarks>
/// One node only, as the turn itself is: a parked turn lives in this node's memory, and a resume must reach it.
/// </remarks>
public sealed class AgentRuns(
    AgentTurnHost host,
    IAgentSessionStore store,
    AgentsOptions options,
    ILogger<AgentRuns> logger) : IAsyncDisposable {
    /// <summary>The code of a turn refused because its user has <see cref="AgentsOptions.MaxTurnsPerUser"/> open.</summary>
    public const string TooManyTurns = "agents.too_many_turns";

    /// <summary>The code of a turn cancelled because one of its interrupts expired.</summary>
    public const string InterruptExpired = "agents.interrupt_expired";

    /// <summary>The code of a turn cancelled because the host stops.</summary>
    public const string HostStopping = "agents.host_stopping";

    /// <summary>The code of a turn cancelled because the run that streamed it went away before it ended.</summary>
    public const string ConsumerLeft = "agents.consumer_left";

    private readonly ConcurrentDictionary<string, AgentLiveTurn> _turns = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _stopping;

    internal AgentLiveTurn? Find(string sessionId) {
        return _turns.GetValueOrDefault(sessionId);
    }

    internal bool IsOpen(string sessionId) {
        return _turns.ContainsKey(sessionId);
    }

    /// <summary>Starts a turn attached to the run that sends its message, or refuses it.</summary>
    internal Result<AgentLiveTurn> Start(AgentTurn turn, Channel<AgentTurnItem> items, string ownerKey) {
        AgentLiveTurn live;
        lock (_gate) {
            if (_stopping)
                return AppError.Conflict("The host is stopping; no turn starts.", HostStopping);
            if (_turns.ContainsKey(turn.Session.Id))
                return AppError.Conflict("The session's previous turn still runs.", AgentSessions.TurnRunning);
            if (_turns.Values.Count(t => string.Equals(t.OwnerKey, ownerKey, StringComparison.Ordinal)) >=
                options.MaxTurnsPerUser)
                return AppError.Conflict(
                    $"You have {options.MaxTurnsPerUser} turns open, running or waiting for your answer; answer or " +
                    "finish one first.", TooManyTurns);

            live = new AgentLiveTurn(turn, items.Reader, ownerKey) { Attached = true };
            _turns[turn.Session.Id] = live;
        }

        live.Running = RunAsync(live, items.Writer);
        return live;
    }

    private async Task RunAsync(AgentLiveTurn live, ChannelWriter<AgentTurnItem> writer) {
        var ct = live.Cancellation.Token;
        // The runtime runs on its own: the run that started the turn reads its items, and a parked turn's tool calls
        // wait in the broker while no run reads.
        await Task.Yield();
        try {
            await host.Runtime.RunTurnAsync(live.Turn, ct).ConfigureAwait(false);
            if (!live.Turn.HasEnded && !ct.IsCancellationRequested)
                live.Turn.Emit(new AgentTurnFailed { Code = "agent.failed", Message = "The turn ended without an answer." });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Cancelled: the run, if one reads, reports why.
        }
        catch (Exception ex) {
            logger.LogError(ex, "Turn of agent session {SessionId} failed", live.SessionId);
            live.Turn.Emit(new AgentTurnFailed { Code = "agent.failed", Message = "The turn failed." });
        }
        finally {
            writer.TryComplete();
            // A wait the runtime left behind (a tool call of a turn it gave up on) is dropped with the turn.
            await live.Cancellation.CancelAsync().ConfigureAwait(false);
            await CloseIfParkedAsync(live).ConfigureAwait(false);
        }
    }

    // The runtime ended the turn while it was parked (the runtime was lost, or it failed): no run reads the end item,
    // so the turn is closed here with that item's code, and the next run starts afresh (FR-013).
    private async Task CloseIfParkedAsync(AgentLiveTurn live) {
        lock (live.Gate)
            if (live.Attached || live.Cancelling)
                return;

        var code = "agent.failed";
        while (live.Items.TryRead(out var item))
            if (item is AgentTurnFailed failed)
                code = failed.Code;
        await CancelAsync(live, code, awaitRunning: false).ConfigureAwait(false);
    }

    /// <summary>Records what an item opens or closes, and schedules the expiry of an opened interrupt.</summary>
    internal void Track(AgentLiveTurn live, AgentTurnItem item) {
        lock (live.Gate) {
            switch (item) {
                case AgentToolCallsRequested requested:
                    // The model sends its next message only once every call of the last one is done: the latest
                    // message's calls are the ones a run waits for.
                    live.Requested.UnionWith(requested.ToolCallIds);
                    live.Batch.Clear();
                    live.Batch.UnionWith(requested.ToolCallIds);
                    break;
                case AgentToolCallStarted started:
                    live.Started.Add(started.ToolCallId);
                    break;
                case AgentToolCallFinished finished:
                    live.Finished.Add(finished.ToolCallId);
                    break;
                case AgentInterruptOpened opened:
                    live.Open[opened.InterruptId] = opened;
                    ScheduleExpiry(live);
                    break;
                case { EndsTurn: true }:
                    live.Ended = true;
                    break;
            }
        }
    }

    /// <summary>
    /// Whether the run may end on the turn's open interrupts (FR-022): something waits for the user, every tool call
    /// the runtime started belongs to a model message it announced, and each announced call is finished or waits.
    /// </summary>
    internal static bool Settled(AgentLiveTurn live) {
        lock (live.Gate) {
            if (live.Open.Count == 0 || live.Ended)
                return false;
            if (!live.Started.IsSubsetOf(live.Requested))
                return false;

            var waiting = live.Open.Values.Select(static open => open.ToolCallId).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var unmatched = live.Open.Values.Count(open => open.ToolCallId is null || !live.Batch.Contains(open.ToolCallId));
            var pending = live.Batch.Count(id => !live.Finished.Contains(id) && !waiting.Contains(id));
            // A question without a tool call (an MCP server's elicitation, or ask_user when the runtime does not name the
            // call) stands for one of the calls that neither finished nor opened an interrupt of their own.
            return pending <= unmatched;
        }
    }

    internal IReadOnlyList<AgentInterruptOpened> OpenInterrupts(AgentLiveTurn live) {
        lock (live.Gate)
            return live.Open.Values.ToArray();
    }

    /// <summary>Attaches a resume run; <see langword="false"/> when another run reads the turn or it is being cancelled.</summary>
    internal bool TryAttach(AgentLiveTurn live) {
        lock (live.Gate) {
            if (live.Attached || live.Cancelling)
                return false;
            live.Attached = true;
            return true;
        }
    }

    /// <summary>Answers the open interrupts of a resume the run has checked, and closes them.</summary>
    internal void Answer(AgentLiveTurn live, IReadOnlyList<(AgentInterruptOpened Interrupt, AgentResumeAnswer Answer)> answers) {
        lock (live.Gate) {
            foreach (var (interrupt, answer) in answers) {
                live.Open.Remove(interrupt.InterruptId);
                host.Interrupts.TryAnswer(live.SessionId, interrupt.InterruptId, answer);
            }

            ScheduleExpiry(live);
        }
    }

    /// <summary>Detaches the run that ended on interrupts: the turn waits here for the resume.</summary>
    internal void Park(AgentLiveTurn live) {
        lock (live.Gate)
            live.Attached = false;
    }

    /// <summary>Forgets a turn that ended.</summary>
    internal void Forget(AgentLiveTurn live) {
        lock (live.Gate) {
            live.Expiry?.Dispose();
            live.Expiry = null;
        }

        Remove(live);
    }

    /// <summary>
    /// Cancels a turn: the runtime aborts it, its open interrupts are dropped and nothing acts on them, and the session's
    /// transcript records each open tool call as not run.
    /// </summary>
    internal async Task CancelAsync(AgentLiveTurn live, string code, bool awaitRunning = true) {
        IReadOnlyList<AgentInterruptOpened> open;
        lock (live.Gate) {
            if (live.Cancelling)
                return;
            live.Cancelling = true;
            live.CancelCode = code;
            live.Expiry?.Dispose();
            live.Expiry = null;
            open = live.Open.Values.ToArray();
            live.Open.Clear();
        }

        logger.LogInformation("Cancelling the turn of agent session {SessionId}: {Code}", live.SessionId, code);
        try {
            await live.Cancellation.CancelAsync().ConfigureAwait(false);
            if (awaitRunning)
                await live.Running.ConfigureAwait(false);
            await AgentTranscript.RecordNotRunAsync(store.Of(live.Turn.Session), live.SessionId, open, code, live.Finished, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            logger.LogError(ex, "Cancelling the turn of agent session {SessionId} failed", live.SessionId);
        }
        finally {
            Remove(live);
        }
    }

    /// <summary>Completes when the session has no open turn.</summary>
    internal Task WhenClosedAsync(string sessionId) {
        return _turns.TryGetValue(sessionId, out var live) ? live.Closed.Task : Task.CompletedTask;
    }

    private void Remove(AgentLiveTurn live) {
        _turns.TryRemove(new KeyValuePair<string, AgentLiveTurn>(live.SessionId, live));
        live.Closed.TrySetResult();
    }

    // Called under the turn's gate: one timer at the earliest open deadline; firing cancels the turn (ADR-0211).
    private void ScheduleExpiry(AgentLiveTurn live) {
        live.Expiry?.Dispose();
        live.Expiry = null;
        if (live.Open.Count == 0)
            return;

        var due = live.Open.Values.Min(static open => open.ExpiresAt) - host.Time.GetUtcNow();
        live.Expiry = host.Time.CreateTimer(_ => _ = CancelAsync(live, InterruptExpired),
            null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Cancels every open turn, and lets no further one start.</summary>
    public async Task StopAsync(CancellationToken cancellationToken) {
        AgentLiveTurn[] open;
        lock (_gate) {
            _stopping = true;
            open = _turns.Values.ToArray();
        }

        await Task.WhenAll(open.Select(live => CancelAsync(live, HostStopping))).WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }
}

/// <summary>
/// Cancels the open turns when the host stops. It needs nothing before that: a host without an agent runtime is told so by the start
/// check, which could not speak if a hosted service failed to be made.
/// </summary>
internal sealed class AgentRunsAtStop(IServiceProvider services) : IHostedService {
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return services.GetService<IAgentRuntime>() is null
            ? Task.CompletedTask
            : services.GetRequiredService<AgentRuns>().StopAsync(cancellationToken);
    }
}

/// <summary>A turn of one session that is open on this node: running, or parked on its interrupts.</summary>
internal sealed class AgentLiveTurn(AgentTurn turn, ChannelReader<AgentTurnItem> items, string ownerKey) {
    public Lock Gate { get; } = new();

    public AgentTurn Turn => turn;

    public string SessionId => turn.Session.Id;

    public string OwnerKey => ownerKey;

    public ChannelReader<AgentTurnItem> Items => items;

    public CancellationTokenSource Cancellation { get; } = new();

    public Task Running { get; set; } = Task.CompletedTask;

    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The open interrupts, in the order they opened.</summary>
    public Dictionary<string, AgentInterruptOpened> Open { get; } = new(StringComparer.Ordinal);

    /// <summary>Every tool call the runtime announced in this turn.</summary>
    public HashSet<string> Requested { get; } = new(StringComparer.Ordinal);

    /// <summary>The tool calls of the latest model message.</summary>
    public HashSet<string> Batch { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Started { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Finished { get; } = new(StringComparer.Ordinal);

    public bool Attached { get; set; }

    public bool Ended { get; set; }

    public bool Cancelling { get; set; }

    public string? CancelCode { get; set; }

    public ITimer? Expiry { get; set; }
}
