using System.Diagnostics;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Journals;

/// <summary><see cref="IJournalReader{T}"/>: pages from the database until it is at the end, and then what the feed has.</summary>
/// <remarks>A stream lives long, so nothing of it is on the session of the caller's scope, which would keep a connection.</remarks>
internal sealed class SqlJournalReader<T>(
    IServiceProvider services, JournalFeeds feeds, JournalCatalog catalog, IJournalStore entries)
    : IJournalReader<T> where T : class {
    private const int PageSize = 100;

    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<JournalItem<TItem>>>> ReadAsync<TItem>(JournalReadOptions options, Func<T, TItem?> select,
        CancellationToken ct = default) where TItem : class {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(select);
        var known = catalog.For(typeof(T));
        var journal = known.Descriptor.Name;
        if (options.Key is not null && known.Descriptor.KeyOf is null)
            throw new ArgumentException($"The journal '{journal}' has no key. Name the member in [Journal(Key = nameof(…))], or read all of it.",
                nameof(options));

        var tenancy = services.GetService<ITenantContext>();
        var tenant = tenancy is { IsSystemScope: false } ? tenancy.TenantId : null;
        var source = new Source(journal, tenant, tenancy is { IsSystemScope: true }, options.Key);

        await using var scope = feeds.CreateScope(tenant, out var inTenant);
        using var _ = inTenant;
        await using var call = JournalStoreCall.Open(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<SqlJournalStore>().PrepareAsync(call, ct).ConfigureAwait(false);
        var bounds = await call.Session.QueryFirstOrDefaultAsync<BoundsRow>(
                $"""
                 SELECT j.last_number, (SELECT p.first_number FROM {call.Tables.P} p WHERE p.journal = j.name ORDER BY p.first_number LIMIT 1) AS first_number
                 FROM {call.Tables.J} j WHERE j.name = {journal}
                 """, ct)
            .ConfigureAwait(false);
        var last = bounds?.LastNumber ?? 0;
        var beforeFirst = bounds?.FirstNumber - 1 ?? last;
        if (options.After is { } after && (after < beforeFirst || after > last))
            return AppError.Conflict($"The entries after number {after} are not there any more. Load the state again and read from now on.",
                JournalReadErrors.PositionLost);

        var from = options.After ?? (options.Start == JournalStart.Beginning ? beforeFirst : last);
        return Result.Success(ItemsAsync(source, call.Key, from, select));
    }

    private async IAsyncEnumerable<JournalItem<TItem>> ItemsAsync<TItem>(Source source, string store, long position, Func<T, TItem?> select,
        [EnumeratorCancellation] CancellationToken ct = default) where TItem : class {
        // A reader that is cut off before its first entry knows where to go on.
        yield return new JournalItem<TItem>(position, null);

        var told = position;
        var toldAt = Stopwatch.GetTimestamp();
        var feed = feeds.Enter(store, source.Journal);
        JournalTelemetry.Reads(source.Journal, 1);
        try {
            var epoch = feed.Tail.Epoch;
            while (!feeds.Stopping.IsCancellationRequested) {
                var tail = feed.Tail;
                if (tail.Epoch != epoch) throw Lost(source.Journal, position);

                if (position >= tail.To) {
                    await tail.Next.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var (page, to) = position >= tail.From
                    ? (tail.Entries.Where(entry => entry.Number > position && source.Has(entry)), tail.To)
                    : await PageAsync(source, position, tail.To, ct).ConfigureAwait(false);
                foreach (var entry in page.ToArray()) {
                    ct.ThrowIfCancellationRequested();
                    if (select((T)entries.Read(source.Journal, entry.ToStored(""))) is not { } value) continue;

                    (told, toldAt) = (entry.Number, Stopwatch.GetTimestamp());
                    yield return new JournalItem<TItem>(entry.Number, value);
                }

                position = to;
                if (told == position || Stopwatch.GetElapsedTime(toldAt) < feeds.MarkInterval) continue;

                (told, toldAt) = (position, Stopwatch.GetTimestamp());
                yield return new JournalItem<TItem>(position, null);
            }
        }
        finally {
            JournalTelemetry.Reads(source.Journal, -1);
            await feeds.LeaveAsync(feed).ConfigureAwait(false);
        }
    }

    private async Task<(IEnumerable<EntryRow> Entries, long To)> PageAsync(Source source, long position, long end, CancellationToken ct) {
        await using var scope = feeds.CreateScope(source.Tenant, out var inTenant);
        using var _ = inTenant;
        await using var call = JournalStoreCall.Open(scope.ServiceProvider);
        var part = await call.Session.QueryFirstOrDefaultAsync<PartRow>(
                $"""
                 SELECT * FROM {call.Tables.P} WHERE journal = {source.Journal} AND (last_number IS NULL OR last_number > {position})
                 ORDER BY first_number LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
        if (part is null || part.FirstNumber > position + 1) throw Lost(source.Journal, position);

        var to = Math.Min(part.LastNumber ?? end, end);
        var page = await call.Session.QueryAsync<EntryRow>(
                $"""
                 SELECT * FROM {call.Tables.E} WHERE part = {part.Part} AND number > {position} AND number <= {to}{source.Condition()}
                 ORDER BY number LIMIT {PageSize}
                 """, ct)
            .ConfigureAwait(false);
        return (page, page.Count == PageSize ? page[^1].Number : to);
    }

    private static InvalidOperationException Lost(string journal, long position) {
        return new InvalidOperationException(
            $"The entries of the journal '{journal}' after number {position} went before the stream read them. Load the state again and read from now on.");
    }

    /// <summary>Which entries a stream answers.</summary>
    private sealed record Source(string Journal, string? Tenant, bool EveryTenant, string? Key) {
        public bool Has(EntryRow entry) {
            return (Key is null || entry.Key == Key) && (EveryTenant || entry.TenantId == Tenant);
        }

        public SqlStatement Condition() {
            var condition = EveryTenant ? SqlStatement.Empty
                : Tenant is null ? SqlStatement.Verbatim(" AND tenant_id IS NULL")
                : new SqlStatement($" AND tenant_id = {Tenant}");
            if (Key is null) return condition;

            // The bucket of a key depends on its tenant, and there is an index on it.
            if (!EveryTenant) condition += new SqlStatement($" AND bucket = {JournalHash.BucketOf(Tenant, Key, Guid.Empty)}");
            return condition + new SqlStatement($" AND key = {Key}");
        }
    }
}
