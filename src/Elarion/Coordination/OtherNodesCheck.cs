using Elarion.Abstractions.Coordination;
using Elarion.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Coordination;

/// <summary>
/// Makes sure that a node that is set up as the only one is (ADR-0300, point 12). It asks at the start and a minute later, and
/// never again when it was alone both times. A node that is still there after the minute is said in the log. When one was there
/// and has gone, a deployment has overlapped, and the node looks at everything again, because it heard nothing of the other one.
/// </summary>
internal sealed class OtherNodesCheck(
    INodeHints hints,
    INodeHintsProvider provider,
    TimeProvider time,
    ILogger<OtherNodesCheck> logger) : BackgroundService {
    /// <summary>How long after its start, and then how often, a node asks again.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>How often the node has asked, for the tests.</summary>
    internal int Asked => Volatile.Read(ref _asked);

    private int _asked;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        // With several nodes, or on a channel of the application's, the others are expected.
        if (hints is not InProcessNodeHints alone || BuildTimeExport.IsRunning) return;

        var wasThere = false;
        var isSaid = false;
        // The first question has no weight of its own: a deployment that overlaps is no mistake.
        for (var answers = 0;;) {
            if (await FindAsync(stoppingToken).ConfigureAwait(false) is { } others) {
                answers++;
                if (others.Count > 0) {
                    wasThere = true;
                    if (answers > 1 && !isSaid) {
                        isSaid = true;
                        logger.LogWarning(
                            "Another node works on this database: {OtherNodes}. This node is set up as the only one, so neither "
                            + "hears what the other one changes: cached results, settings and client events stay on their node, and "
                            + "work waits for the next poll. Set {Setting} to true on every node.",
                            string.Join(", ", others), NodeHintsOptions.SeveralNodesKey);
                    }
                }
                else if (answers > 1) {
                    if (wasThere) alone.LookAgain();
                    return;
                }
            }

            try {
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                return;
            }
        }
    }

    private async ValueTask<IReadOnlyList<string>?> FindAsync(CancellationToken stoppingToken) {
        try {
            return await provider.FindOtherNodesAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (!stoppingToken.IsCancellationRequested) {
            // The database is away or refuses the question. It is only a warning that is lost, so this is no error.
            logger.LogDebug(failure, "Asking for other nodes failed; it is tried again in {Interval}.", Interval);
            return null;
        }
        catch (Exception) {
            return null;
        }
        finally {
            Interlocked.Increment(ref _asked);
        }
    }
}
