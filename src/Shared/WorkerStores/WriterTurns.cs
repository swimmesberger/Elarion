using System.Diagnostics;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.WorkerStores;

/// <summary>
/// SQLite: lets the other workers of a store have the file, so one that lives can renew its lease; compiled into the packages
/// of the queue and of the journal.
/// </summary>
/// <remarks>
/// SQLite's writers wait for the file in no order, and the one that just committed has it again before the others ask. So a
/// node whose handlers write one after the other may keep it for many times the lease, and one that works would count as dead.
/// Hence a node starts nothing while another worker is silent, long before that one's lease ends, until it renewed or had its
/// turn, and takes nothing from one that had none. PostgreSQL's renewals wait for nobody.
/// </remarks>
/// <param name="scopes">The store's scopes.</param>
/// <param name="workers">The table of the workers, with their <c>id</c> and <c>lease_until</c>.</param>
/// <param name="own">The id of this worker.</param>
/// <param name="lease">How long a lease lasts.</param>
/// <param name="running">How much of this worker runs that may write.</param>
/// <param name="goOn">Called when this node may start again.</param>
/// <param name="logger">The logger of the worker.</param>
internal sealed class WriterTurns(IServiceScopeFactory scopes, SqlStatement workers, Func<Guid> own, Func<TimeSpan> lease, Func<int> running, Action goOn,
    ILogger logger) {
    // How long the file is free of this node's handlers before a worker that stays silent counts as one that had its turn. Its
    // driver asks for the file every 150 milliseconds.
    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(1);

    private volatile bool _yields;
    private volatile bool _suspects;
    private volatile HashSet<Guid> _hadTurn = [];
    // The workers whose lease was over in the last round, and when it was first seen.
    private Dictionary<Guid, long> _suspected = [];

    /// <summary>Whether nothing may start now, because another worker needs the file.</summary>
    public bool Yields => _yields;

    /// <summary>
    /// Those of <paramref name="gone"/>, whose lease is over, that are dead: it was over in an earlier round too, and they had
    /// their turn meanwhile. A clock alone does not say whether the handlers of this node kept the file from them.
    /// </summary>
    public HashSet<Guid> StillGone(IReadOnlyCollection<Guid> gone) {
        var seen = gone.ToDictionary(static id => id, id => _suspected.GetValueOrDefault(id, Stopwatch.GetTimestamp()));
        _suspected = seen;
        var hadTurn = _hadTurn;
        _suspects = gone.Any(id => !hadTurn.Contains(id));
        return [.. gone.Where(id => hadTurn.Contains(id) && Stopwatch.GetElapsedTime(seen[id]) > lease() / 4)];
    }

    /// <summary>
    /// Watches the others until <paramref name="ended"/>. It only reads, so it waits for nobody, and it asks only while something
    /// runs here or a lease is over.
    /// </summary>
    public async Task WatchAsync(CancellationToken ended) {
        long? quietSince = null, freeSince = null;
        var before = 0;
        while (true) {
            await Task.Delay(_yields ? Turn / 20 : lease() / 10, ended).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ended.IsCancellationRequested) return;

            var runs = running();
            if (runs == 0 && !_yields && !_suspects) continue;

            try {
                var silent = await SilentAsync(ended).ConfigureAwait(false);
                var now = Stopwatch.GetTimestamp();
                // What still waits for the file here ends one after the other, and each may have been before the silent one. When
                // nothing ended for a whole lease, what runs is not waiting for the file.
                quietSince = _yields && runs == before ? quietSince ?? now : null;
                freeSince = _yields && runs == 0 ? freeSince ?? now : null;
                before = runs;
                var isOver = freeSince is { } free && Stopwatch.GetElapsedTime(free, now) > Turn
                             || quietSince is { } quiet && Stopwatch.GetElapsedTime(quiet, now) > lease();
                var hadTurn = isOver ? [.. silent] : silent.Where(_hadTurn.Contains).ToHashSet();
                _hadTurn = hadTurn;
                var yielded = _yields;
                _yields = silent.Exists(id => !hadTurn.Contains(id));
                if (yielded && !_yields) goOn();
            }
            catch (Exception) when (ended.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                logger.LogDebug(ex, "The other workers could not be read; the next look tries again.");
            }
        }
    }

    // Two renewals that did not come, as a worker renews five times in a lease.
    private async Task<List<Guid>> SilentAsync(CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValuesAsync<Guid>(
                $"SELECT id FROM {workers} WHERE id <> {own()} AND lease_until < {StoreDialect.Sqlite.LeaseClock(lease() * 2 / 5)}", ct)
            .ConfigureAwait(false);
    }
}
