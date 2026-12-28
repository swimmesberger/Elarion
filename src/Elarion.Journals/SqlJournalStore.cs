using System.Diagnostics;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary><see cref="IJournalStore"/> on the scope's SQL session.</summary>
internal sealed class SqlJournalStore(
    IServiceProvider services, JournalDatabase database, JournalCatalog catalog, IElarionJsonSerialization json,
    IOptionsMonitor<JournalsOptions> options, TimeProvider time) : IJournalStore {
    // One lock per key would fill the server's lock table, so above this many the append takes the journal's alone.
    private const int MaxKeyLocks = 64;

    private static readonly SqlStatement Columns =
        SqlStatement.Verbatim("journal, id, name, bucket, key, body, tenant_id, trace_parent, appended_on_utc");

    /// <inheritdoc />
    public async ValueTask AppendAsync(string journal, IReadOnlyList<NewEntry> entries, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(entries);
        _ = catalog.Journal(journal);
        if (entries.Count == 0) return;

        await using var store = JournalStoreCall.Open(services);
        await PrepareAsync(store, ct).ConfigureAwait(false);
        var sql = await database.DialectAsync(store.Session, ct).ConfigureAwait(false);
        var trace = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;
        var now = time.GetUtcNow();
        if (!sql.IsPostgreSql) await InsertOnSqliteAsync(store, journal, entries, trace, now, ct).ConfigureAwait(false);
        else if (entries.Count == 1) await InsertOneAsync(store, journal, entries[0], trace, now, ct).ConfigureAwait(false);
        else await InsertManyAsync(store, journal, entries, trace, now, ct).ConfigureAwait(false);

        JournalTelemetry.RecordAppended(journal, entries.Count);
        store.Services.GetRequiredService<JournalCommitted>().Appended(store.Key);
    }

    // The locks stand in a WITH the insert reads from, so an entry takes its place behind the last commit of its key.
    private static Task InsertOneAsync(JournalStoreCall store, string journal, NewEntry entry, string? trace, DateTimeOffset now,
        CancellationToken ct) {
        var bucket = JournalHash.BucketOf(store.Tenant, entry.Key, entry.Id);
        var values = new SqlStatement(
            $"{journal}, {entry.Id}, {entry.Name}, {bucket}, {entry.Key}, {entry.Body}, {store.Tenant}, {trace}, {now}");
        if (entry.Key is null) return store.Session.ExecuteAsync($"INSERT INTO {store.Tables.I} ({Columns}) VALUES ({values})", ct);

        return store.Session.ExecuteAsync(
            $"""
             WITH journal AS MATERIALIZED (SELECT pg_advisory_xact_lock_shared(hashtextextended({LockOf(store, journal)}, 0))),
             key AS MATERIALIZED (SELECT pg_advisory_xact_lock(hashtextextended({LockOf(store, journal, entry.Key)}, 0)) FROM journal)
             INSERT INTO {store.Tables.I} ({Columns}) SELECT {values} FROM key
             """, ct);
    }

    private static Task InsertManyAsync(JournalStoreCall store, string journal, IReadOnlyList<NewEntry> entries, string? trace,
        DateTimeOffset now, CancellationToken ct) {
        string[] keys = [
            .. entries.Where(static entry => entry.Key is not null).Select(static entry => entry.Key!).Distinct(StringComparer.Ordinal)
                .Select(key => LockOf(store, journal, key))
        ];
        var locks = keys.Length switch {
            0 => SqlStatement.Verbatim("SELECT 1"),
            > MaxKeyLocks => new SqlStatement($"SELECT count(*) FROM (SELECT pg_advisory_xact_lock(hashtextextended({LockOf(store, journal)}, 0))) l"),
            // In one order, so two of these do not wait for each other.
            _ => new SqlStatement(
                $"""
                 SELECT count(pg_advisory_xact_lock(k.lock)) FROM (
                     SELECT DISTINCT hashtextextended(t.text, 0) AS lock
                     FROM (SELECT pg_advisory_xact_lock_shared(hashtextextended({LockOf(store, journal)}, 0)) OFFSET 0) j,
                         unnest({SqlArray.Of(keys)}) AS t(text)
                     ORDER BY 1 OFFSET 0) k
                 """)
        };
        return store.Session.ExecuteAsync(
            $"""
             WITH locks AS MATERIALIZED ({locks})
             INSERT INTO {store.Tables.I} ({Columns})
             SELECT {journal}, e.id, e.name, e.bucket, CASE WHEN e.keyed THEN e.key END, e.body, {store.Tenant}, {trace}, {now}
             FROM locks CROSS JOIN unnest({SqlArray.Of(entries.Select(static entry => entry.Id))}, {SqlArray.Of(entries.Select(static entry => entry.Name))},
                 {SqlArray.Of(entries.Select(entry => JournalHash.BucketOf(store.Tenant, entry.Key, entry.Id)))},
                 {SqlArray.Of(entries.Select(static entry => entry.Key is not null))}, {SqlArray.Of(entries.Select(static entry => entry.Key ?? ""))},
                 {SqlArray.Of(entries.Select(static entry => entry.Body))}) WITH ORDINALITY AS e(id, name, bucket, keyed, key, body, n)
             ORDER BY e.n
             """, ct);
    }

    // One writer: the order of the commits is the order of the places without a lock.
    private static async Task InsertOnSqliteAsync(JournalStoreCall store, string journal, IReadOnlyList<NewEntry> entries, string? trace,
        DateTimeOffset now, CancellationToken ct) {
        await using var unit = entries.Count > 100
            ? await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
        foreach (var some in entries.Chunk(100)) {
            var values = SqlStatement.Empty;
            foreach (var entry in some) {
                if (entry != some[0]) values += SqlStatement.Verbatim(", ");
                values += new SqlStatement(
                    $"""
                     ({journal}, {entry.Id}, {entry.Name}, {JournalHash.BucketOf(store.Tenant, entry.Key, entry.Id)}, {entry.Key}, {entry.Body},
                         {store.Tenant}, {trace}, {now})
                     """);
            }

            await store.Session.ExecuteAsync($"INSERT INTO {store.Tables.I} ({Columns}) VALUES {values}", ct).ConfigureAwait(false);
        }

        if (unit is not null) await unit.CommitAsync(ct).ConfigureAwait(false);
    }

    // The texts of the locks: their scope is elarion.journal.append.
    private static string LockOf(JournalStoreCall store, string journal) {
        return $"elarion.journal.append:{store.Tables.Journals}:{journal}";
    }

    private static string LockOf(JournalStoreCall store, string journal, string key) {
        return $"{LockOf(store, journal)}:{JournalHash.InTenant(store.Tenant, key)}";
    }

    /// <summary>Makes sure that the store knows the journals and consumers of this build; asked once per store.</summary>
    public async ValueTask PrepareAsync(JournalStoreCall store, CancellationToken ct) {
        if (database.IsPrepared(store.Key)) return;

        // Rows this very transaction wrote may still be rolled back.
        var committed = store.Services.GetRequiredService<JournalCommitted>();
        if (committed.Prepared) return;

        var steps = await StepsAsync(store, ct).ConfigureAwait(false);
        if (await steps.IsPreparedAsync(store.Session, ct).ConfigureAwait(false)) {
            database.Prepared(store.Key);
            return;
        }

        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        committed.PreparedHere();
        await steps.PrepareAsync(store.Session, ct).ConfigureAwait(false);
        committed.Changed(store.Key);
        await unit.CommitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<JournalSteps> StepsAsync(JournalStoreCall store, CancellationToken ct) {
        return new JournalSteps(await database.DialectAsync(store.Session, ct).ConfigureAwait(false), store.Tables, catalog, options.CurrentValue, time);
    }

    /// <inheritdoc />
    public object Read(string journal, StoredEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        var type = catalog.Journal(journal).Named(entry.Name) ?? throw new UnreadablePayloadException(
            $"The journal '{journal}' has no entry type of the name '{entry.Name}'. Deploy the version that has it, or list the former name in "
            + "the Aliases of its [JournalEntry].");
        try {
            return type.Deserialize(entry.Body, json.Options);
        }
        catch (Exception ex) {
            throw UnreadablePayloadException.Of(ex, type.Type, json.Options);
        }
    }
}

/// <summary><see cref="IJournal{T}"/>: finds the entry's name and key, and appends it.</summary>
internal sealed class SqlJournal<T>(SqlJournalStore store, JournalCatalog catalog, IElarionJsonSerialization json, TimeProvider time) : IJournal<T>
    where T : class {
    /// <inheritdoc />
    public async ValueTask<Guid> AppendAsync(T entry, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(entry);
        var journal = catalog.For(typeof(T));
        var appended = ToNew(journal, entry);
        await store.AppendAsync(journal.Descriptor.Name, [appended], ct).ConfigureAwait(false);
        return appended.Id;
    }

    /// <inheritdoc />
    public ValueTask AppendManyAsync(IReadOnlyCollection<T> entries, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(entries);
        var journal = catalog.For(typeof(T));
        return store.AppendAsync(journal.Descriptor.Name, [.. entries.Select(entry => ToNew(journal, entry))], ct);
    }

    private NewEntry ToNew(JournalCatalog.Known journal, T entry) {
        var type = journal.TypeOf(entry);
        return new NewEntry {
            Id = Guid.CreateVersion7(time.GetUtcNow()), Name = type.Name, Body = type.Serialize(entry, json.Options),
            Key = journal.Descriptor.KeyOf?.Invoke(entry)
        };
    }
}
