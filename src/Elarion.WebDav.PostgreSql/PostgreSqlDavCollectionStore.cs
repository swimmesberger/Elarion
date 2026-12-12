using System.Runtime.CompilerServices;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.Options;

namespace Elarion.WebDav.PostgreSql;

/// <summary>
/// The durable <see cref="IDavCollectionStore"/>, written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145) on PostgreSQL.
/// </summary>
/// <remarks>
/// <para>
/// Scoped, on the request's session: a write joins the unit of work's transaction when one is open, so a published
/// object becomes visible exactly when the handler commits and disappears with a rollback (spec 0006 FR-005), whether
/// the handler wrote through the session or through an EF Core context enlisted in it (ADR-0142). Without one, the
/// write runs in a unit of work of its own on the same session.
/// </para>
/// <para>
/// A publish first compares the stored entity tag without a lock and writes nothing when it is equal (FR-006). Every
/// other change takes the collection's row lock (<c>SELECT … FOR UPDATE</c>), so concurrent publishers of one collection
/// on any node serialise and their counters strictly increase, appends one journal row per changed member, and prunes the
/// collection's journal rows beyond <see cref="WebDavOptions.MaxJournalRowsPerCollection"/> or older than
/// <see cref="WebDavOptions.JournalRetention"/>, raising the low-water mark in the same transaction (FR-021).
/// </para>
/// </remarks>
internal sealed class PostgreSqlDavCollectionStore(
    ISqlSession session,
    IUnitOfWork unitOfWork,
    IOptions<WebDavOptions> options,
    TimeProvider timeProvider) : IDavCollectionStore {
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DavCollectionState>> GetStatesAsync(IReadOnlyList<DavCollectionAddress> addresses,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count == 0) return [];

        var ids = addresses.Select(static address => address.Id).Distinct().ToArray();
        var rows = await session.QueryAsync<DavCollectionRow>(
                $"{DavCollectionRow.Select} WHERE id = ANY({SqlArray.Of(ids)})", cancellationToken)
            .ConfigureAwait(false);
        var found = rows.ToDictionary(static row => row.Id);

        return [
            .. addresses.Select(address => found.TryGetValue(address.Id, out var row)
                ? new DavCollectionState(address, row.SyncSeq, row.LowWater)
                : new DavCollectionState(address, 0, 0)),
        ];
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DavMember> ListMembersAsync(Guid collectionId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        var rows = await session.QueryAsync<DavMemberRow>(
                $"SELECT name, etag, content_type, size, uid FROM {DavObjectRow.Table} WHERE collection_id = {collectionId} ORDER BY name",
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in rows)
            yield return new DavMember { Name = row.Name, ETag = row.ETag, ContentType = row.ContentType, Size = row.Size };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DavStoredObject> GetObjectsAsync(Guid collectionId, IReadOnlyCollection<string> names,
        bool includeContent, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0) yield break;

        var distinct = names.Distinct(StringComparer.Ordinal).ToArray();
        if (includeContent) {
            var objects = await session.QueryAsync<DavObjectRow>(
                    $"{DavObjectRow.Select} WHERE collection_id = {collectionId} AND name = ANY({SqlArray.Of(distinct)}) ORDER BY name",
                    cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in objects) yield return ToStoredObject(row);
            yield break;
        }

        var members = await session.QueryAsync<DavMemberRow>(
                $"""
                 SELECT name, etag, content_type, size, uid FROM {DavObjectRow.Table}
                 WHERE collection_id = {collectionId} AND name = ANY({SqlArray.Of(distinct)}) ORDER BY name
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in members)
            yield return new DavStoredObject {
                Name = row.Name, ETag = row.ETag, ContentType = row.ContentType, Size = row.Size, Uid = row.Uid,
                Content = ReadOnlyMemory<byte>.Empty,
            };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DavStoredObject> GetCandidatesAsync(Guid collectionId, DateTimeOffset? start,
        DateTimeOffset? end, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        // An object without a start covers every range; an open bound of the query drops its condition (a bound
        // parameter that is only compared with NULL has no type PostgreSQL could infer).
        var from = start?.ToUniversalTime();
        var until = end?.ToUniversalTime();
        var rows = await session.QueryAsync<DavObjectRow>(
                (from, until) switch {
                    (null, null) => new SqlStatement($"{DavObjectRow.Select} WHERE collection_id = {collectionId} ORDER BY name"),
                    (null, { } u) => new SqlStatement(
                        $"""
                         {DavObjectRow.Select} WHERE collection_id = {collectionId}
                         AND (range_start IS NULL OR range_start <= {u}) ORDER BY name
                         """),
                    ({ } f, null) => new SqlStatement(
                        $"""
                         {DavObjectRow.Select} WHERE collection_id = {collectionId}
                         AND (range_start IS NULL OR range_end IS NULL OR range_end >= {f}) ORDER BY name
                         """),
                    ({ } f, { } u) => new SqlStatement(
                        $"""
                         {DavObjectRow.Select} WHERE collection_id = {collectionId}
                         AND (range_start IS NULL OR (range_start <= {u} AND (range_end IS NULL OR range_end >= {f}))) ORDER BY name
                         """),
                },
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in rows) yield return ToStoredObject(row);
    }

    /// <inheritdoc />
    public async ValueTask<DavChangeSet?> GetChangesAsync(Guid collectionId, long sinceSeq,
        CancellationToken cancellationToken = default) {
        // One statement, so the counter, the low-water mark and the journal rows come from one snapshot: the rows answered
        // end exactly at the counter answered.
        var rows = await session.QueryAsync<DavChangeFeedRow>(
                $"""
                 SELECT col.sync_seq, col.low_water, chg.seq, chg.name, chg.op
                 FROM {DavCollectionRow.Table} col
                 LEFT JOIN {DavChangeRow.Table} chg
                     ON chg.collection_id = col.id AND chg.seq > {sinceSeq} AND chg.seq <= col.sync_seq
                 WHERE col.id = {collectionId}
                 ORDER BY chg.seq
                 """,
                cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0) return sinceSeq == 0 ? new DavChangeSet(0, []) : null;

        var current = rows[0].SyncSeq;
        var lowWater = rows[0].LowWater;
        if (sinceSeq < lowWater || sinceSeq > current) return null;

        var changes = new List<DavChange>(rows.Count);
        foreach (var row in rows)
            if (row.Seq is { } seq)
                changes.Add(new DavChange(row.Name!, (DavChangeKind)row.Op!.Value, seq));

        return new DavChangeSet(current, changes);
    }

    /// <inheritdoc />
    public async ValueTask<DavPublishOutcome> PublishAsync(DavCollectionAddress address, DavObjectContent content,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(content);

        // Equal bytes write nothing, without a lock: re-publishing after every save costs no client a refetch (FR-006).
        if (await GetETagAsync(address.Id, content.Name, cancellationToken).ConfigureAwait(false) == content.ETag)
            return DavPublishOutcome.Unchanged;

        await using var transaction = await BeginAsync(cancellationToken).ConfigureAwait(false);
        var seq = await LockAsync(address, cancellationToken).ConfigureAwait(false);
        var existing = await GetETagAsync(address.Id, content.Name, cancellationToken).ConfigureAwait(false);
        if (existing == content.ETag) {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return DavPublishOutcome.Unchanged;
        }

        var kind = existing is null ? DavChangeKind.Added : DavChangeKind.Changed;
        await UpsertAsync(address.Id, content, cancellationToken).ConfigureAwait(false);
        await RecordAsync(address.Id, [(content.Name, kind)], seq, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return kind == DavChangeKind.Added ? DavPublishOutcome.Added : DavPublishOutcome.Changed;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(DavCollectionAddress address, string name,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (await GetETagAsync(address.Id, name, cancellationToken).ConfigureAwait(false) is null) return false;

        await using var transaction = await BeginAsync(cancellationToken).ConfigureAwait(false);
        var seq = await LockAsync(address, cancellationToken).ConfigureAwait(false);
        var deleted = await session.ExecuteAsync(
                $"DELETE FROM {DavObjectRow.Table} WHERE collection_id = {address.Id} AND name = {name}", cancellationToken)
            .ConfigureAwait(false);
        if (deleted > 0)
            await RecordAsync(address.Id, [(name, DavChangeKind.Removed)], seq, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted > 0;
    }

    /// <inheritdoc />
    public async ValueTask<DavReplaceOutcome> ReplaceAsync(DavCollectionAddress address,
        IAsyncEnumerable<DavObjectContent> contents, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(contents);

        await using var transaction = await BeginAsync(cancellationToken).ConfigureAwait(false);
        var seq = await LockAsync(address, cancellationToken).ConfigureAwait(false);

        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var member in ListMembersAsync(address.Id, cancellationToken).ConfigureAwait(false))
            stored[member.Name] = member.ETag;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changes = new List<(string Name, DavChangeKind Kind)>();
        int added = 0, changed = 0;
        await foreach (var content in contents.WithCancellation(cancellationToken).ConfigureAwait(false)) {
            seen.Add(content.Name);
            if (stored.TryGetValue(content.Name, out var etag) && etag == content.ETag) continue;
            var kind = etag is null ? DavChangeKind.Added : DavChangeKind.Changed;
            await UpsertAsync(address.Id, content, cancellationToken).ConfigureAwait(false);
            stored[content.Name] = content.ETag;
            changes.RemoveAll(change => change.Name == content.Name);
            changes.Add((content.Name, kind));
        }

        foreach (var (_, kind) in changes)
            if (kind == DavChangeKind.Added) added++;
            else changed++;

        var gone = stored.Keys.Where(name => !seen.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (gone.Length > 0) {
            await session.ExecuteAsync(
                    $"DELETE FROM {DavObjectRow.Table} WHERE collection_id = {address.Id} AND name = ANY({SqlArray.Of(gone)})",
                    cancellationToken)
                .ConfigureAwait(false);
            changes.AddRange(gone.Select(static name => (name, DavChangeKind.Removed)));
        }

        if (changes.Count > 0) await RecordAsync(address.Id, changes, seq, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DavReplaceOutcome(added, changed, gone.Length);
    }

    private Task<string?> GetETagAsync(Guid collectionId, string name, CancellationToken cancellationToken) =>
        session.QueryValueOrDefaultAsync<string>(
            $"SELECT etag FROM {DavObjectRow.Table} WHERE collection_id = {collectionId} AND name = {name}", cancellationToken);

    // Creates the collection row when it is missing, then takes its row lock and returns its counter. The lock is held to
    // the end of the transaction, so the counter read here is the one this writer increments.
    private async ValueTask<long> LockAsync(DavCollectionAddress address, CancellationToken cancellationToken) {
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DavCollectionRow.Table} (id, kind, source, key, sync_seq, low_water)
                 VALUES ({address.Id}, {address.Kind}, {address.Source}, {address.Key}, 0, 0)
                 ON CONFLICT DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return await session.QueryValueAsync<long>(
                $"SELECT sync_seq FROM {DavCollectionRow.Table} WHERE id = {address.Id} FOR UPDATE", cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask UpsertAsync(Guid collectionId, DavObjectContent content, CancellationToken cancellationToken) {
        var bytes = content.Content.ToArray();
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DavObjectRow.Table}
                     (collection_id, name, uid, etag, content, content_type, range_start, range_end, size)
                 VALUES ({collectionId}, {content.Name}, {content.Uid}, {content.ETag}, {bytes}, {content.ContentType},
                         {content.RangeStart?.ToUniversalTime()}, {content.RangeEnd?.ToUniversalTime()}, {(long)bytes.Length})
                 ON CONFLICT (collection_id, name) DO UPDATE SET
                     uid = EXCLUDED.uid, etag = EXCLUDED.etag, content = EXCLUDED.content,
                     content_type = EXCLUDED.content_type, range_start = EXCLUDED.range_start,
                     range_end = EXCLUDED.range_end, size = EXCLUDED.size
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    // One counter value per change, in order, so a sync answer can be cut after any change; then the journal is pruned and
    // the low-water mark raised in the same transaction.
    private async ValueTask RecordAsync(Guid collectionId, IReadOnlyList<(string Name, DavChangeKind Kind)> changes,
        long seq, CancellationToken cancellationToken) {
        var now = timeProvider.GetUtcNow();
        foreach (var (name, kind) in changes) {
            seq++;
            await session.ExecuteAsync(
                    $"""
                     INSERT INTO {DavChangeRow.Table} (collection_id, seq, name, op, changed_at)
                     VALUES ({collectionId}, {seq}, {name}, {(short)kind}, {now})
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var settings = options.Value;
        var keepAbove = seq - settings.MaxJournalRowsPerCollection;
        var cutoff = now - settings.JournalRetention;
        await session.ExecuteAsync(
                $"""
                 WITH pruned AS (
                     DELETE FROM {DavChangeRow.Table}
                     WHERE collection_id = {collectionId} AND (seq <= {keepAbove} OR changed_at < {cutoff})
                     RETURNING seq)
                 UPDATE {DavCollectionRow.Table}
                 SET sync_seq = {seq}, low_water = GREATEST(low_water, COALESCE((SELECT MAX(seq) FROM pruned), 0))
                 WHERE id = {collectionId}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Joins the unit of work's open transaction, or opens a unit of work of its own on the session.
    private async ValueTask<WriteScope> BeginAsync(CancellationToken cancellationToken) {
        if (session.CurrentTransaction is not null) return new WriteScope(null);
        return new WriteScope(await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false));
    }

    private static DavStoredObject ToStoredObject(DavObjectRow row) => new() {
        Name = row.Name,
        ETag = row.ETag,
        ContentType = row.ContentType,
        Size = row.Size,
        Uid = row.Uid,
        Content = row.Content,
    };

    private sealed class WriteScope(IUnitOfWorkScope? owned) : IAsyncDisposable {
        public ValueTask CommitAsync(CancellationToken cancellationToken) =>
            owned?.CommitAsync(cancellationToken) ?? ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
