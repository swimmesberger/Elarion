using Elarion.Abstractions.Coordination;
using Elarion.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Coordination;

/// <summary>
/// Makes sure that a node that is set up as the only one is (ADR-0300, point 12). It asks at the start and a minute later, and
/// never again once it is alone. A node that two answers in a row name is said in the log. When one was there and has gone, a
/// deployment has overlapped, and the node looks at everything again, because it heard nothing of the other one.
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

        IReadOnlyList<string>? before = null;
        var isSaid = false;
        while (true) {
            if (await FindAsync(stoppingToken).ConfigureAwait(false) is { } others) {
                // One that is there for the first time says nothing: a deployment that overlaps is no mistake, nor are two in a row.
                if (before is not null) {
                    var stayed = before.Intersect(others, StringComparer.Ordinal).ToArray();
                    if (stayed.Length > 0 && !isSaid) {
                        isSaid = true;
                        logger.LogWarning(
                            "Another node works on this database: {OtherNodes}. This node is set up as the only one, so neither "
                            + "hears what the other one changes: cached results, settings and client events stay on their node, and "
                            + "a message or command for the other one waits until that one looks by itself, which may take "
                            + "minutes. Set {Setting} to true on every node.",
                            string.Join(", ", stayed), NodeHintsOptions.SeveralNodesKey);
                    }

                    if (stayed.Length < before.Count) alone.LookAgain();
                    if (others.Count == 0) return;
                }

                before = others;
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
