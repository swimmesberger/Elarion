using System.Data.Common;
using System.Transactions;
using Elarion.Abstractions.Coordination;

namespace Elarion.Sql;

/// <summary>
/// The hints that go with the commits of one <see cref="SqlSession"/> (ADR-0300). The session drives it around its own commit
/// instead of enlisting it as a participant: participants flush in the order they enlisted, and the hints have to come after
/// all of them, right before the commit.
/// </summary>
internal sealed class SqlCommitHints(SqlSession session, INodeHints hints) : ICommitHints {
    private List<NodeHint>? _with;
    private List<NodeHint>? _after;
    private List<(string Name, int With, int After)>? _savepoints;
    private List<Registration>? _beforeCommit;

    /// <inheritdoc />
    public async ValueTask SendAsync(string channel, string text, CancellationToken cancellationToken = default) {
        NodeHint.Check(channel, text);
        if (session.CurrentTransaction is not null) {
            Add(ref _with, new NodeHint(channel, text));
            return;
        }

        if (Transaction.Current is { } ambient) {
            ambient.TransactionCompleted += (_, completed) => {
                if (completed.Transaction?.TransactionInformation.Status != TransactionStatus.Aborted) hints.Send(channel, text);
            };
            return;
        }

        await hints.SendAsync(channel, text).ConfigureAwait(false);
        if (hints.ReachesOtherNodes) await hints.CatchUpAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void SendAfterCommit(string channel, string text) {
        NodeHint.Check(channel, text);
        if (session.CurrentTransaction is null) hints.Send(channel, text);
        else Add(ref _after, new NodeHint(channel, text));
    }

    /// <inheritdoc />
    public IDisposable BeforeEachCommit(Func<CancellationToken, ValueTask> work) {
        ArgumentNullException.ThrowIfNull(work);
        var registration = new Registration(this, work);
        (_beforeCommit ??= []).Add(registration);
        return registration;
    }

    /// <summary>
    /// Called when everything of the transaction is written and nothing but its commit follows. Returns what has to be told
    /// how the commit ended, or <see langword="null"/> when it carries nothing.
    /// </summary>
    internal async ValueTask<Commit?> PrepareAsync(DbTransaction transaction, DbDataSource? dataSource, CancellationToken ct) {
        if (_beforeCommit is { Count: > 0 } registered)
            foreach (var registration in registered.ToArray())
                await registration.Work(ct).ConfigureAwait(false);

        if (_with is not { Count: > 0 } && _after is not { Count: > 0 }) {
            Clear();
            return null;
        }

        var (with, after) = (_with ?? [], _after ?? []);
        Clear();
        if (with.Count > 0 && dataSource is not null && hints is ISqlTransactionHints carried && carried.IsCarriedBy(dataSource)) {
            await carried.SendAsync(transaction, with, ct).ConfigureAwait(false);
            return new Commit(hints, [], after, true);
        }

        return new Commit(hints, with, after, false);
    }

    /// <summary>The transaction ended without a commit: what it would have sent is not true.</summary>
    internal void Clear() {
        (_with, _after, _savepoints) = (null, null, null);
    }

    internal void Savepoint(SqlSavepointAction action, string name) {
        if (action == SqlSavepointAction.Created) {
            (_savepoints ??= []).Add((name, _with?.Count ?? 0, _after?.Count ?? 0));
            return;
        }

        var index = _savepoints?.FindLastIndex(savepoint => string.Equals(savepoint.Name, name, StringComparison.Ordinal)) ?? -1;
        if (index < 0) {
            // Created before anybody asked for these hints: everything came after it.
            if (action == SqlSavepointAction.RolledBackTo) Clear();
            return;
        }

        var (_, with, after) = _savepoints![index];
        if (action == SqlSavepointAction.Released) {
            _savepoints.RemoveRange(index, _savepoints.Count - index);
            return;
        }

        // The savepoint stays; what came after it is gone.
        _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
        if (_with?.Count > with) _with.RemoveRange(with, _with.Count - with);
        if (_after?.Count > after) _after.RemoveRange(after, _after.Count - after);
    }

    // Equal ones go once: a batch that evicts the same tag a thousand times says it once.
    private static void Add(ref List<NodeHint>? list, NodeHint hint) {
        list ??= [];
        if (list.Count == 0 || list[^1] != hint) list.Add(hint);
    }

    private sealed class Registration(SqlCommitHints owner, Func<CancellationToken, ValueTask> work) : IDisposable {
        public Func<CancellationToken, ValueTask> Work { get; } = work;

        public void Dispose() {
            owner._beforeCommit?.Remove(this);
        }
    }

    /// <summary>A commit that is under way, and what follows it.</summary>
    internal sealed class Commit {
        private readonly INodeHints _hints;
        private readonly List<NodeHint> _after;
        private readonly bool _isCarried;
        private readonly TaskCompletionSource<bool>? _ended;
        private readonly Task _sending = Task.CompletedTask;

        public Commit(INodeHints hints, List<NodeHint> following, List<NodeHint> after, bool isCarried) {
            (_hints, _after, _isCarried) = (hints, after, isCarried);
            if (following.Count == 0) return;

            // Handed over before the commit, so that a request that arrives while it is under way can wait for them.
            // Continued on this thread: on a host of one node everybody has heard them when Ended returns.
            var ended = _ended = new TaskCompletionSource<bool>();
            _sending = following.Count == 1
                ? hints.SendAsync(following[0].Channel, following[0].Text, ended.Task)
                : Task.WhenAll(following.Select(hint => hints.SendAsync(hint.Channel, hint.Text, ended.Task)));
        }

        /// <summary>
        /// The commit ended. When nobody knows how, because the connection broke, it counts as committed: an eviction or a
        /// setting that is read again for nothing does no harm.
        /// </summary>
        public void Ended(bool committed) {
            _ended?.TrySetResult(committed);
            if (!committed) return;

            foreach (var hint in _after) _hints.Send(hint.Channel, hint.Text);
        }

        /// <summary>Waits until the hints are out and this node has heard them.</summary>
        public async ValueTask HeardAsync() {
            await _sending.ConfigureAwait(false);
            // Not the caller's token: the commit has happened, and the wait has a limit of its own.
            if (_hints.ReachesOtherNodes && (_isCarried || _ended is not null))
                await _hints.CatchUpAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
