using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Elarion.Agents;

namespace AguiSpike.AgUi;

/// <summary>What a run left open: an approval the parked turn waits for, or a decision the person makes.</summary>
public sealed record OpenInterrupt {
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string ToolCallId { get; init; }

    public AgentApprovalRequested? Approval { get; init; }

    public AgentDecisionRequired? Decision { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>
/// A turn that outlives the run that started it. AG-UI ends a run at an interrupt, while Elarion's turn keeps its tool
/// function waiting in the runtime: the turn's items are pumped into a buffer that the next run (the resume) reads on.
/// </summary>
public sealed class ParkedTurn {
    private int _attached;

    public required string SessionId { get; init; }

    public Channel<AgentTurnItem> Items { get; } = Channel.CreateUnbounded<AgentTurnItem>();

    public CancellationTokenSource Abort { get; } = new();

    public Task Pump { get; set; } = Task.CompletedTask;

    /// <summary>The interrupts the last run ended with; the next run must answer them all.</summary>
    public Dictionary<string, OpenInterrupt> Open { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the turn itself ended (its end item was read); open decisions may still remain.</summary>
    public bool TurnEnded { get; set; }

    /// <summary>Counts detaches, so a reaper scheduled for an old one does nothing.</summary>
    public int Generation { get; set; }

    public bool TryAttach() => Interlocked.CompareExchange(ref _attached, 1, 0) == 0;

    public void Detach() => Volatile.Write(ref _attached, 0);

    public bool IsAttached => Volatile.Read(ref _attached) == 1;
}

/// <summary>The parked turns of this node, by session id. One node only, as the turn itself is (ADR-0207).</summary>
public sealed class TurnBridge(ILogger<TurnBridge> logger) {
    private readonly ConcurrentDictionary<string, ParkedTurn> _turns = new(StringComparer.Ordinal);

    /// <summary>How long past the last interrupt's expiry a parked turn nobody resumes is kept before it is aborted.</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(5);

    public ParkedTurn? Find(string sessionId) => _turns.GetValueOrDefault(sessionId);

    public ParkedTurn Park(string sessionId, IAsyncEnumerable<AgentTurnItem> items) {
        var turn = new ParkedTurn { SessionId = sessionId };
        if (!_turns.TryAdd(sessionId, turn))
            throw new InvalidOperationException("The session already has a parked turn.");
        // The pump owns the enumeration: stopping it is what aborts Elarion's turn (and drops its approvals).
        turn.Pump = Task.Run(async () => {
            try {
                await foreach (var item in items.WithCancellation(turn.Abort.Token))
                    await turn.Items.Writer.WriteAsync(item, CancellationToken.None);
            }
            catch (OperationCanceledException) when (turn.Abort.IsCancellationRequested) {
            }
            catch (Exception ex) {
                logger.LogError(ex, "The pump of session {SessionId} failed", sessionId);
            }
            finally {
                turn.Items.Writer.TryComplete();
            }
        });
        return turn;
    }

    /// <summary>Aborts the turn and forgets it: the consumer went away mid-run, or nobody resumed in time.</summary>
    public async Task AbortAsync(ParkedTurn turn, string why) {
        logger.LogInformation("Aborting the parked turn of session {SessionId}: {Why}", turn.SessionId, why);
        _turns.TryRemove(new KeyValuePair<string, ParkedTurn>(turn.SessionId, turn));
        await turn.Abort.CancelAsync();
        await turn.Pump;
    }

    /// <summary>Forgets a turn that ended with nothing left open.</summary>
    public void Forget(ParkedTurn turn) => _turns.TryRemove(new KeyValuePair<string, ParkedTurn>(turn.SessionId, turn));

    /// <summary>
    /// Detaches a run that ended with interrupts. When nobody resumes the turn before the last approval's expiry plus
    /// the grace, the turn is aborted: FR-012's "the consumer went away", read for a protocol where ending the stream
    /// is normal.
    /// </summary>
    public void Detach(ParkedTurn turn, TimeProvider time) {
        var generation = ++turn.Generation;
        turn.Detach();
        var expiry = turn.Open.Values.Select(static open => open.ExpiresAt).Where(static at => at is not null).Max();
        if (expiry is null)
            return;
        var delay = expiry.Value - time.GetUtcNow() + Grace;
        _ = Task.Run(async () => {
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
            if (turn.Generation == generation && !turn.IsAttached && Find(turn.SessionId) == turn)
                await AbortAsync(turn, "nobody resumed it before its interrupts expired");
        });
    }

    internal static JsonElement Element(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
