using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Journals;
using Elarion.Sql;
using Elarion.WorkerStores;

namespace Elarion.Journals;

/// <summary>
/// Numbers what was appended (ADR-0275, point 15), begins and drops the parts the entries are kept in, and writes the rows of
/// the journals and consumers this build knows. Every method runs in the transaction of its caller.
/// </summary>
/// <remarks>
/// The step holds the row of its journal, so one runs at a time, and moves what it sees from the inbox: committed entries
/// only. The lock on a key is held from before an entry's place in the inbox is taken until the commit, so of two entries of
/// a key the later one has the higher place, and whoever sees it sees the earlier one too.
/// </remarks>
internal sealed class JournalSteps(StoreDialect sql, JournalTables tables, JournalCatalog catalog, JournalsOptions options, TimeProvider time) {
    /// <summary>The most entries one step moves, so its transaction stays short.</summary>
    public const int StepSize = 1000;

    // A part takes the entries of a tenth of the days they are kept, so they go no later than that after their time.
    private const int PartsPerKeepDays = 10;

    private static readonly SqlStatement EntryColumns =
        SqlStatement.Verbatim("id, name, bucket, key, body, tenant_id, trace_parent, appended_on_utc");

    /// <summary>Numbers up to <see cref="StepSize"/> entries.</summary>
    /// <returns>The journal's last number, the part it is in, and whether more may wait.</returns>
    public async Task<(long Last, int? Part, bool More)> StepAsync(ISqlStatementSession on, string journal, CancellationToken ct) {
        if (await LockAsync(on, journal, ct).ConfigureAwait(false) is not { } row) return (0, null, false);

        var waits = await on.QueryValueOrDefaultAsync<long?>($"SELECT seq FROM {tables.I} WHERE journal = {journal} ORDER BY seq LIMIT 1", ct)
            .ConfigureAwait(false);
        if (waits is null) return (row.LastNumber, row.Part, false);

        var part = row.Part is { } current && time.GetUtcNow() - row.PartBeganOnUtc < PartLength(row.KeepDays)
            ? current
            : await BeginPartAsync(on, row, ct).ConfigureAwait(false);
        var last = sql.IsPostgreSql
            ? await MoveAsync(on, row, part, ct).ConfigureAwait(false)
            : await MoveOnSqliteAsync(on, row, part, ct).ConfigureAwait(false);
        return (last, part, last - row.LastNumber == StepSize);
    }

    public Task<JournalRow?> LockAsync(ISqlStatementSession on, string journal, CancellationToken ct) {
        return on.QueryFirstOrDefaultAsync<JournalRow>($"SELECT * FROM {tables.J} WHERE name = {journal}{sql.ForUpdate}", ct);
    }

    // A statement of its own after the lock, so its snapshot has everything the step before it left.
    private Task<long> MoveAsync(ISqlStatementSession on, JournalRow row, int part, CancellationToken ct) {
        return on.QueryValueAsync<long>(
            $"""
             WITH moved AS (
                 DELETE FROM {tables.I} WHERE journal = {row.Name} AND seq IN (
                     SELECT seq FROM {tables.I} WHERE journal = {row.Name} ORDER BY seq LIMIT {StepSize})
                 RETURNING *),
             numbered AS (
                 INSERT INTO {tables.E} (part, number, {EntryColumns})
                 SELECT {part}, {row.LastNumber} + row_number() OVER (ORDER BY seq), {EntryColumns} FROM moved
                 RETURNING number)
             UPDATE {tables.J} SET last_number = last_number + (SELECT count(*) FROM numbered) WHERE name = {row.Name}
             RETURNING last_number
             """, ct);
    }

    private async Task<long> MoveOnSqliteAsync(ISqlStatementSession on, JournalRow row, int part, CancellationToken ct) {
        var next = new SqlStatement($"SELECT seq FROM {tables.I} WHERE journal = {row.Name} ORDER BY seq LIMIT {StepSize}");
        var moved = await on.ExecuteAsync(
                $"""
                 INSERT INTO {tables.E} (part, number, {EntryColumns})
                 SELECT {part}, {row.LastNumber} + row_number() OVER (ORDER BY seq), {EntryColumns} FROM {tables.I} WHERE seq IN ({next})
                 """, ct)
            .ConfigureAwait(false);
        await on.ExecuteAsync($"DELETE FROM {tables.I} WHERE seq IN ({next})", ct).ConfigureAwait(false);
        await on.ExecuteAsync($"UPDATE {tables.J} SET last_number = {row.LastNumber + moved} WHERE name = {row.Name}", ct).ConfigureAwait(false);
        return row.LastNumber + moved;
    }

    // ---- Parts ------------------------------------------------------------------------------------

    public static TimeSpan PartLength(int keepDays) {
        return TimeSpan.FromDays(keepDays) / PartsPerKeepDays;
    }

    [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "Constant names and a number.")]
    private async Task<int> BeginPartAsync(ISqlStatementSession on, JournalRow row, CancellationToken ct) {
        await EndPartAsync(on, row, ct).ConfigureAwait(false);
        var part = await on.QueryValueAsync<int>(
                $"INSERT INTO {tables.P} (journal, first_number) VALUES ({row.Name}, {row.LastNumber + 1}) RETURNING part", ct)
            .ConfigureAwait(false);
        if (sql.IsPostgreSql) {
            // Attached and not created as a partition, which would lock the table against every reader. One may be left from a
            // table that was emptied and counts its parts from the start again.
            var partition = tables.Partition(part);
            var attached = await on.QueryValueAsync<bool>($"SELECT to_regclass({partition}) IS NOT NULL", ct).ConfigureAwait(false);
            if (!attached)
                await on.ExecuteAsync(SqlStatement.Verbatim(
                        $"""
                         CREATE TABLE {partition} (LIKE {tables.Entries} INCLUDING DEFAULTS INCLUDING CONSTRAINTS);
                         ALTER TABLE {tables.Entries} ATTACH PARTITION {partition} FOR VALUES IN ({part})
                         """), ct)
                    .ConfigureAwait(false);
        }

        await on.ExecuteAsync($"UPDATE {tables.J} SET part = {part}, part_began_on_utc = {time.GetUtcNow()} WHERE name = {row.Name}", ct)
            .ConfigureAwait(false);
        return part;
    }

    /// <summary>Ends the part that takes the journal's entries; the next step begins another one.</summary>
    public async Task EndPartAsync(ISqlStatementSession on, JournalRow row, CancellationToken ct) {
        if (row.Part is not { } part) return;

        await on.ExecuteAsync(
                $"UPDATE {tables.P} SET last_number = {row.LastNumber}, ended_on_utc = {time.GetUtcNow()} WHERE part = {part}", ct)
            .ConfigureAwait(false);
        await on.ExecuteAsync($"UPDATE {tables.J} SET part = NULL, part_began_on_utc = NULL WHERE name = {row.Name}", ct).ConfigureAwait(false);
    }

    [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "A constant name and a number.")]
    public async Task DropPartAsync(ISqlStatementSession on, PartRow part, CancellationToken ct) {
        await on.ExecuteAsync(sql.IsPostgreSql
                ? SqlStatement.Verbatim($"DROP TABLE IF EXISTS {tables.Partition(part.Part)}")
                : new SqlStatement($"DELETE FROM {tables.E} WHERE part = {part.Part}"), ct)
            .ConfigureAwait(false);
        await on.ExecuteAsync($"DELETE FROM {tables.P} WHERE part = {part.Part}", ct).ConfigureAwait(false);
    }

    // ---- What this build knows --------------------------------------------------------------------

    public int KeepDaysOf(JournalDescriptor journal) {
        return options.ByName.TryGetValue(journal.Name, out var own) && own.KeepDays is { } days ? days : journal.KeepDays;
    }

    /// <summary>Whether every journal and consumer of this build has its rows.</summary>
    public async Task<bool> IsPreparedAsync(ISqlStatementSession on, CancellationToken ct) {
        string[] journals = [.. catalog.Journals.Select(static journal => journal.Descriptor.Name)];
        if (journals.Length == 0) return true;

        var known = await on.QueryValueAsync<long>($"SELECT count(*) FROM {tables.J} WHERE name {sql.In(journals)}", ct).ConfigureAwait(false);
        if (known < journals.Length) return false;
        if (catalog.ConsumerNames.Count == 0) return true;

        var consumers = await on.QueryAsync<ConsumerRow>($"SELECT * FROM {tables.C} WHERE name {sql.In(catalog.ConsumerNames)}", ct)
            .ConfigureAwait(false);
        foreach (var stored in consumers)
            if (catalog.Consumer(stored.Name)!.Journal is var journal && journal != stored.Journal)
                throw new InvalidOperationException(
                    $"The consumer '{stored.Name}' reads the journal '{journal}', but its stored position is one of the journal '{stored.Journal}'. "
                    + "Give the consumer another name; it is a new one.");

        return consumers.Count == catalog.ConsumerNames.Count;
    }

    /// <summary>
    /// Writes the missing rows. A new consumer starts where the journal ends now, so an entry that is appended after this
    /// reaches it, whatever build appends it.
    /// </summary>
    public async Task PrepareAsync(ISqlStatementSession on, CancellationToken ct) {
        foreach (var journal in catalog.Journals)
            await on.ExecuteAsync(
                    $"""
                     INSERT INTO {tables.J} (name, keep_days, last_number) VALUES ({journal.Descriptor.Name}, {KeepDaysOf(journal.Descriptor)}, 0)
                     ON CONFLICT (name) DO NOTHING
                     """, ct)
                .ConfigureAwait(false);
        if (catalog.Consumers.Count == 0) return;

        var known = await on.QueryValuesAsync<string>($"SELECT name FROM {tables.C} WHERE name {sql.In(catalog.ConsumerNames)}", ct)
            .ConfigureAwait(false);
        var missing = catalog.Consumers.ExceptBy(known, static consumer => consumer.Name).ToList();
        foreach (var renamed in missing.Where(static consumer => consumer.Aliases.Count > 0).ToArray())
            if (await TakeOverAsync(on, renamed, ct).ConfigureAwait(false)) missing.Remove(renamed);
        foreach (var journal in missing.GroupBy(static consumer => consumer.Journal)) {
            var last = await StepToEndAsync(on, journal.Key, ct).ConfigureAwait(false);
            foreach (var consumer in journal) {
                var added = await on.ExecuteAsync(
                        $"""
                         INSERT INTO {tables.C} (name, journal, created_on_utc, revision)
                         VALUES ({consumer.Name}, {consumer.Journal}, {time.GetUtcNow()}, 0) ON CONFLICT (name) DO NOTHING
                         """, ct)
                    .ConfigureAwait(false);
                if (added == 0) continue; // Another node was first.

                var position = consumer.Start == JournalStart.End ? last : await BeforeFirstAsync(on, journal.Key, last, ct).ConfigureAwait(false);
                var slices = SqlStatement.Empty;
                for (var slice = 0; slice < JournalHash.Slices; slice++) {
                    if (slice > 0) slices += SqlStatement.Verbatim(", ");
                    slices += new SqlStatement($"({consumer.Name}, {(short)slice}, {position}, 0, {false}, 0, {false}, 0)");
                }

                await on.ExecuteAsync(
                        $"INSERT INTO {tables.S} (consumer, slice, position, version, has_failed, careful, running, losses) VALUES {slices}", ct)
                    .ConfigureAwait(false);
            }
        }
    }

    // The position of a consumer under its former name becomes this one's. Runs under the former name are at an end: their
    // slices are gone, so none of them moves a position after this, and the row that stays tells hosts that know only the
    // former name not to begin it anew.
    private async Task<bool> TakeOverAsync(ISqlStatementSession on, JournalConsumerDescriptor consumer, CancellationToken ct) {
        var former = await on.QueryValueOrDefaultAsync<string>(
                $"""
                 SELECT name FROM {tables.C} WHERE name {sql.In(consumer.Aliases)} AND journal = {consumer.Journal} AND renamed_to IS NULL
                 ORDER BY created_on_utc LIMIT 1
                 """, ct)
            .ConfigureAwait(false);
        if (former is null) return false;

        // Its slices before its row, as whoever lets a consumer wait takes them; a run that moves a position goes first.
        await on.ExecuteAsync($"UPDATE {tables.S} SET version = version + 1, worker_id = NULL WHERE consumer = {former}", ct).ConfigureAwait(false);
        var added = await on.ExecuteAsync(
                $"""
                 INSERT INTO {tables.C} (name, journal, created_on_utc, paused_on_utc, pause_note, lost_from, lost_to, revision)
                 SELECT {consumer.Name}, journal, created_on_utc, paused_on_utc, pause_note, lost_from, lost_to, 0
                 FROM {tables.C} WHERE name = {former} AND renamed_to IS NULL ON CONFLICT (name) DO NOTHING
                 """, ct)
            .ConfigureAwait(false);
        if (added == 0) return true; // Another node was first.

        await on.ExecuteAsync(
                $"""
                 INSERT INTO {tables.S} (consumer, slice, position, version, has_failed, careful, trying, running, losses, held_until, hold_reason)
                 SELECT {consumer.Name}, slice, position, 0, has_failed, careful, trying, {false}, losses, held_until, hold_reason
                 FROM {tables.S} WHERE consumer = {former}
                 """, ct)
            .ConfigureAwait(false);
        await on.ExecuteAsync($"DELETE FROM {tables.S} WHERE consumer = {former}", ct).ConfigureAwait(false);
        await on.ExecuteAsync($"UPDATE {tables.C} SET renamed_to = {consumer.Name}, revision = revision + 1 WHERE name = {former}", ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Numbers everything that committed, and keeps the journal's row until the transaction ends.</summary>
    public async Task<long> StepToEndAsync(ISqlStatementSession on, string journal, CancellationToken ct) {
        while (true) {
            var (last, _, more) = await StepAsync(on, journal, ct).ConfigureAwait(false);
            if (!more) return last;
        }
    }

    /// <summary>The position before the first entry that is kept.</summary>
    public async Task<long> BeforeFirstAsync(ISqlStatementSession on, string journal, long last, CancellationToken ct) {
        return await on.QueryValueOrDefaultAsync<long?>(
                   $"SELECT first_number FROM {tables.P} WHERE journal = {journal} ORDER BY first_number LIMIT 1", ct)
               .ConfigureAwait(false) - 1 ?? last;
    }
}
