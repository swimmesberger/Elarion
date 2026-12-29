using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>How a call's rows reach the table.</summary>
internal enum BulkWriteMechanism {
    /// <summary>One binary <c>COPY</c> into the table.</summary>
    Direct,

    /// <summary>
    /// One <c>INSERT … SELECT … FROM unnest(…)</c> over one array parameter per column, with the conflict clause of
    /// an upsert; no database object is created.
    /// </summary>
    Arrays,

    /// <summary>
    /// In one transaction: a temporary table shaped like the written columns, a binary <c>COPY</c> into it, one
    /// <c>INSERT … SELECT</c> from it into the table (with the conflict clause of an upsert), and its drop.
    /// </summary>
    Staged
}

/// <summary>
/// The one entry behind every bulk verb: the provider check, the validation, the choice of mechanism, and the
/// statements, all on the context's own connection.
/// </summary>
/// <remarks>
/// The connection is opened through EF's bookkeeping (<c>Database.OpenConnectionAsync</c>) and closed again only
/// if this call opened it. Every statement but the binary <c>COPY</c> is a command of the context's pipeline
/// (<see cref="BulkCommandPipeline"/>, FR-035), so the application's command interceptors run before it and its
/// command logging shows it; a <c>COPY</c> into the target table is preceded by one such command, the row-level
/// security check. The pipeline's commands take the context's command timeout, and so does the importer. A call
/// that sends more than one writing statement runs in <c>Database.CurrentTransaction</c> when there is one, else in
/// a transaction of its own, so it is all or nothing either way.
/// </remarks>
internal static class BulkWriteExecutor {
    /// <summary>The EF Core provider the bulk verbs run on.</summary>
    internal const string SupportedProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>
    /// The most rows an upsert or a read-back sends over arrays; a larger source is staged. At least 1,000 (FR-029).
    /// Set from the benchmark (ADR-0249, "Benchmarks"): one statement over arrays is faster than staging up to about
    /// 4,000 to 6,500 rows and creates no table. A constant, not an option (FR-033).
    /// </summary>
    internal const int ArrayThreshold = 4_000;

    /// <summary>
    /// The most rows a plain insert sends over arrays; a larger source is copied straight into the table. Set from the
    /// benchmark: the arrays are faster than the direct copy with its row-level security check up to about 2,500 rows,
    /// and slower from there on. A constant, not an option (FR-033).
    /// </summary>
    internal const int InsertArrayThreshold = 2_000;

    // Keyed by the context whose calls it forces, and gone with it; empty in an application.
    private static readonly ConditionalWeakTable<DbContext, ForcedMechanism> Forced = new();

    /// <summary>
    /// Makes the bulk calls on <paramref name="context"/> take <paramref name="mechanism"/> instead of the one
    /// <see cref="Choose"/> picks, until the result is disposed. For tests and benchmarks only; a call the
    /// mechanism cannot carry fails.
    /// </summary>
    internal static IDisposable ForceMechanism(DbContext context, BulkWriteMechanism mechanism) {
        var forced = new ForcedMechanism(context, mechanism);
        Forced.Add(context, forced);
        return forced;
    }

    public static async Task<long> ExecuteAsync<TEntity>(
        DbContext context,
        BulkWriteSpec spec,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken)
        where TEntity : class {
        var prepared = Prepare<TEntity>(context, spec);
        int? count = entities switch {
            ICollection<TEntity> collection => collection.Count,
            IReadOnlyCollection<TEntity> collection => collection.Count,
            _ => null
        };
        if (count == 0) return 0;

        if (count is not null)
            return await RunAsync(context, prepared, entities, count,
                    importer => WriteRowsAsync(importer, prepared.Copy, entities, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

        using var rows = entities.GetEnumerator();
        if (!rows.MoveNext()) return 0;

        return await RunAsync(context, prepared, null, null,
                importer => WriteRowsAsync(importer, prepared.Copy, rows, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<long> ExecuteAsync<TEntity>(
        DbContext context,
        BulkWriteSpec spec,
        IAsyncEnumerable<TEntity> entities,
        CancellationToken cancellationToken)
        where TEntity : class {
        var prepared = Prepare<TEntity>(context, spec);

        var rows = entities.GetAsyncEnumerator(cancellationToken);
        try {
            // The first row is awaited before the connection is used, so an empty stream sends nothing.
            if (!await rows.MoveNextAsync().ConfigureAwait(false)) return 0;

            // A stream has no count and must not be held (FR-010), so it never travels as arrays.
            return await RunAsync(context, prepared, null, null,
                    importer => WriteRowsAsync(importer, prepared.Copy, rows, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally {
            await rows.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Inserts or upserts <paramref name="entities"/> and assigns to every instance whose row was written its stored
    /// row's primary key and the values the database generated (FR-024 to FR-027).
    /// </summary>
    /// <remarks>
    /// A returned row is matched to its instance by the source position it carries, never by the position of the
    /// answer (FR-025). For an upsert, and an insert whose key the application assigns, the statement joins the
    /// written rows back to the source on the match key (the primary key for an insert), so the database's own
    /// equality decides, as it decided the conflict: a collation, a time's precision or a numeric scale cannot make a
    /// returned key differ from the instance's. For an insert whose key the database generates, nothing in a row names
    /// its instance, so the statement is a <c>MERGE … ON false</c> that returns the source position (PostgreSQL 17,
    /// FR-027). The call always runs in a transaction (the context's, or one of its own), reads every returned row
    /// before the transaction commits, and assigns only after the statement and its own commit succeeded: a failed
    /// call leaves every instance as it was.
    /// </remarks>
    public static async Task<long> ExecuteReadBackAsync<TEntity>(
        DbContext context,
        BulkWriteSpec spec,
        IReadOnlyCollection<TEntity> entities,
        CancellationToken cancellationToken)
        where TEntity : class {
        var prepared = Prepare<TEntity>(context, spec);
        var readBack = prepared.Copy.ReadBack.Value;
        if (readBack.Refusal is { } refusal) throw new InvalidOperationException(refusal);

        TEntity[] instances = [.. entities];
        if (instances.Length == 0) return 0;

        // The MERGE form where nothing else identifies an instance; else the key the rows are joined back on.
        var shape = prepared.Shape;
        IReadOnlyList<string>? keyColumns = shape.Verb == BulkWriteVerb.Upsert
            ? shape.MatchColumns
            : readBack.GeneratedKeyProperties.Count == 0
                ? readBack.PrimaryKeyColumns
                : null;
        EnsureMatchable(prepared, readBack, instances, keyColumns);
        var entity = prepared.Copy.Target.EntityType.DisplayName();
        var buffer = new BulkReadBackBuffer<TEntity>(instances, readBack.Columns, $"'{entity}'");

        var database = context.Database;
        var openedByUs = await OpenConnectionAsync(database, cancellationToken).ConfigureAwait(false);
        try {
            var pipeline = new BulkCommandPipeline(context);
            // Before any statement: on an older server the call sends nothing (FR-027).
            if (keyColumns is null)
                BulkReadBack.EnsureMergeReturning(pipeline.DbConnection.PostgreSqlVersion, entity,
                    readBack.GeneratedKeyProperties);

            BulkWriteMechanism mechanism;
            if (Forced.TryGetValue(context, out var entry)) {
                var forced = entry.Mechanism;
                EnsureCanCarry(forced, prepared, instances.Length, readBack: true);
                mechanism = forced;
            }
            else {
                mechanism = Choose(shape.Verb, readBack: true, rowSecurityApplies: false, instances.Length,
                    prepared.Copy.ArrayColumns is not null);
            }

            if (mechanism == BulkWriteMechanism.Arrays)
                await ArraysReadBackAsync(pipeline, prepared, readBack, instances, keyColumns, buffer, cancellationToken)
                    .ConfigureAwait(false);
            else
                await StagedAsync(pipeline, prepared,
                    importer => WriteRowsWithOrdinalAsync(importer, prepared.Copy, instances, cancellationToken),
                    withOrdinal: true,
                    stage => {
                        var statement = new BulkStatement();
                        AppendReadBack(statement, prepared, readBack, keyColumns, stage, arrays: false);
                        return ReadBackAsync(pipeline, statement, prepared, buffer, cancellationToken);
                    },
                    cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (openedByUs) await database.CloseConnectionAsync().ConfigureAwait(false);
        }

        // The statement succeeded and a transaction of the call's own committed: only now are the instances changed.
        buffer.Assign();
        return buffer.Rows;
    }

    /// <summary>
    /// The mechanism a call takes. Every verb goes in one statement over arrays when the source is held in memory,
    /// has at most <see cref="ArraysUpTo"/> rows and every column can travel as an array element. Else a plain
    /// insert copies straight into the table unless the table's row-level security applies to the connection's
    /// role, which PostgreSQL refuses for <c>COPY</c>; then it is staged, and the policy checks the <c>INSERT</c> from
    /// the staging table row by row. An upsert needs its conflict clause, which <c>COPY</c> cannot carry, so it is
    /// staged; so is a read-back, which needs <c>RETURNING</c>.
    /// </summary>
    /// <param name="verb">The verb.</param>
    /// <param name="readBack">Whether the call reads back what the database stored.</param>
    /// <param name="rowSecurityApplies">
    /// Whether the table's row-level security applies to the role; read only where <see cref="AsksRowSecurity"/> is
    /// true.
    /// </param>
    /// <param name="count">The number of rows when the source knows it; <see langword="null"/> for a stream.</param>
    /// <param name="arraysCarryColumns">Whether every written column can travel as an array element.</param>
    internal static BulkWriteMechanism Choose(
        BulkWriteVerb verb,
        bool readBack,
        bool rowSecurityApplies,
        int? count,
        bool arraysCarryColumns) {
        if (TakesArrays(verb, readBack, count, arraysCarryColumns)) return BulkWriteMechanism.Arrays;

        return verb == BulkWriteVerb.Insert && !readBack && !rowSecurityApplies
            ? BulkWriteMechanism.Direct
            : BulkWriteMechanism.Staged;
    }

    /// <summary>
    /// Whether <see cref="Choose"/> needs the answer of the row-level security check: for a plain insert that does not
    /// take the arrays. The check is then asked before every such call and not remembered (FR-035): it is the
    /// pipeline command an interceptor runs before, ahead of the <c>COPY</c>, and its answer depends on the role in
    /// force. A read-back never copies into the table, so it never asks.
    /// </summary>
    internal static bool AsksRowSecurity(BulkWriteVerb verb, bool readBack, int? count, bool arraysCarryColumns) {
        return verb == BulkWriteVerb.Insert && !readBack && !TakesArrays(verb, readBack, count, arraysCarryColumns);
    }

    /// <summary>
    /// The most rows a call of <paramref name="verb"/> sends over arrays: <see cref="InsertArrayThreshold"/> for a
    /// plain insert, whose alternative is the direct copy, else <see cref="ArrayThreshold"/>, whose alternative is
    /// staging.
    /// </summary>
    internal static int ArraysUpTo(BulkWriteVerb verb, bool readBack) {
        return verb == BulkWriteVerb.Insert && !readBack ? InsertArrayThreshold : ArrayThreshold;
    }

    private static bool TakesArrays(BulkWriteVerb verb, bool readBack, int? count, bool arraysCarryColumns) {
        return arraysCarryColumns && count is { } rows && rows <= ArraysUpTo(verb, readBack);
    }

    // Everything that can fail without the database fails here, before the source is read or the connection used.
    private static PreparedBulkWrite<TEntity> Prepare<TEntity>(DbContext context, BulkWriteSpec spec)
        where TEntity : class {
        EnsureSupportedProvider(context);
        var copy = BulkCopyPlanCache.Get<TEntity>(context);
        var sqlHelper = context.GetService<ISqlGenerationHelper>();
        var shape = BulkWriteValidator.Validate(copy.Target, spec, sqlHelper,
            context.GetService<IRelationalTypeMappingSource>());
        return new PreparedBulkWrite<TEntity>(copy, shape, sqlHelper);
    }

    private static void EnsureSupportedProvider(DbContext context) {
        var provider = context.Database.ProviderName;
        if (provider == SupportedProvider) return;

        throw new InvalidOperationException(
            $"The bulk verbs run on the EF Core provider '{SupportedProvider}'; the context '{context.GetType().Name}' " +
            $"uses '{provider ?? "no provider"}'. Nothing was sent to the database.");
    }

    private static async Task<long> RunAsync<TEntity>(
        DbContext context,
        PreparedBulkWrite<TEntity> prepared,
        IEnumerable<TEntity>? collection,
        int? count,
        Func<NpgsqlBinaryImporter, Task> writeRows,
        CancellationToken cancellationToken)
        where TEntity : class {
        var database = context.Database;
        var openedByUs = await OpenConnectionAsync(database, cancellationToken).ConfigureAwait(false);
        try {
            var pipeline = new BulkCommandPipeline(context);
            var verb = prepared.Shape.Verb;
            var arraysCarryColumns = prepared.Copy.ArrayColumns is not null;

            BulkWriteMechanism mechanism;
            if (Forced.TryGetValue(context, out var entry)) {
                var forced = entry.Mechanism;
                EnsureCanCarry(forced, prepared, count, readBack: false);
                mechanism = forced;
                // A forced copy sends the check too, whatever it answers: it is the pipeline command before the
                // copy (FR-035).
                if (forced == BulkWriteMechanism.Direct)
                    await RowSecurityAppliesAsync(pipeline, prepared.Copy.DelimitedTable, cancellationToken)
                        .ConfigureAwait(false);
            }
            else {
                // Asked only where the answer decides, which is before every copy: Choose takes the direct
                // mechanism only where AsksRowSecurity is true.
                var rowSecurityApplies = AsksRowSecurity(verb, readBack: false, count, arraysCarryColumns) &&
                                         await RowSecurityAppliesAsync(pipeline, prepared.Copy.DelimitedTable,
                                             cancellationToken).ConfigureAwait(false);
                mechanism = Choose(verb, readBack: false, rowSecurityApplies, count, arraysCarryColumns);
            }

            return mechanism switch {
                BulkWriteMechanism.Direct => await DirectAsync(pipeline, prepared.Copy, writeRows, cancellationToken)
                    .ConfigureAwait(false),
                BulkWriteMechanism.Arrays => await ArraysAsync(pipeline, prepared, collection!, count!.Value,
                    cancellationToken).ConfigureAwait(false),
                _ => await StagedAsync(pipeline, prepared, writeRows, withOrdinal: false,
                    stage => {
                        var statement = new BulkStatement()
                            .Append("INSERT INTO ").Append(prepared.Copy.DelimitedTable).Append(" (")
                            .Append(prepared.Copy.DelimitedColumnList).Append(") SELECT ")
                            .Append(prepared.Copy.DelimitedColumnList).Append(" FROM ").Append(stage);
                        AppendUpsertClauses(statement, prepared, tieBreak: null);
                        return ExecuteWriteAsync(pipeline, statement, prepared, cancellationToken);
                    },
                    cancellationToken).ConfigureAwait(false)
            };
        }
        finally {
            if (openedByUs) await database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static void EnsureCanCarry<TEntity>(
        BulkWriteMechanism mechanism,
        PreparedBulkWrite<TEntity> prepared,
        int? count,
        bool readBack)
        where TEntity : class {
        var possible = mechanism switch {
            BulkWriteMechanism.Direct => prepared.Shape.Verb == BulkWriteVerb.Insert && !readBack,
            BulkWriteMechanism.Arrays => count is not null && prepared.Copy.ArrayColumns is not null,
            _ => true
        };
        if (!possible)
            throw new InvalidOperationException(
                $"The forced mechanism {mechanism} cannot carry this call of '{typeof(TEntity).Name}'.");
    }

    // One COPY statement: all or nothing by itself, inside the context's transaction when it has one. The row-level
    // security check has just gone through the pipeline, so an interceptor's session state is in force.
    private static async Task<long> DirectAsync<TEntity>(
        BulkCommandPipeline pipeline,
        BulkCopyPlan<TEntity> copy,
        Func<NpgsqlBinaryImporter, Task> writeRows,
        CancellationToken cancellationToken)
        where TEntity : class {
        await using var importer = await pipeline.DbConnection
            .BeginBinaryImportAsync(copy.CopyCommand, cancellationToken).ConfigureAwait(false);
        ApplyTimeout(importer, pipeline);
        await writeRows(importer).ConfigureAwait(false);
        return (long)await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // One statement over one array per column: all or nothing by itself, no database object, one round trip.
    private static async Task<long> ArraysAsync<TEntity>(
        BulkCommandPipeline pipeline,
        PreparedBulkWrite<TEntity> prepared,
        IEnumerable<TEntity> rows,
        int count,
        CancellationToken cancellationToken)
        where TEntity : class {
        var copy = prepared.Copy;
        var statement = new BulkStatement();
        var unnest = AddArrays(statement, prepared, rows, count);
        statement
            .Append("INSERT INTO ").Append(copy.DelimitedTable).Append(" (").Append(copy.DelimitedColumnList)
            .Append(") SELECT ").Append(copy.DelimitedColumnList).Append(" FROM ").Append(unnest)
            .Append(" AS s (").Append(copy.DelimitedColumnList).Append(")");
        AppendUpsertClauses(statement, prepared, tieBreak: null);
        return await ExecuteWriteAsync(pipeline, statement, prepared, cancellationToken).ConfigureAwait(false);
    }

    // The read-back over arrays: one statement, in a transaction of the call's own when the context has none, so that
    // a failure found while the returned rows are read (a value the converter refuses, an ambiguous match) undoes the
    // write as well; Npgsql sends the BEGIN with the statement, so it costs the COMMIT's round trip only.
    private static async Task ArraysReadBackAsync<TEntity>(
        BulkCommandPipeline pipeline,
        PreparedBulkWrite<TEntity> prepared,
        BulkReadBackPlan<TEntity> readBack,
        TEntity[] instances,
        IReadOnlyList<string>? keyColumns,
        BulkReadBackBuffer<TEntity> buffer,
        CancellationToken cancellationToken)
        where TEntity : class {
        var statement = new BulkStatement();
        var unnest = AddArrays(statement, prepared, instances, instances.Length);
        var source = $"(SELECT * FROM {unnest} WITH ORDINALITY AS s ({prepared.Copy.DelimitedColumnList}, " +
                     $"{prepared.SqlHelper.DelimitIdentifier(BulkReadBack.OrdinalColumn)}))";
        AppendReadBack(statement, prepared, readBack, keyColumns, source, arrays: true);

        var own = await BeginOwnTransactionAsync(pipeline, cancellationToken).ConfigureAwait(false);
        try {
            await ReadBackAsync(pipeline, statement, prepared, buffer, cancellationToken).ConfigureAwait(false);
            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Fills one array per column from the rows and adds them to the statement as its first parameters; answers
    // "unnest($1, …, $n)".
    private static string AddArrays<TEntity>(
        BulkStatement statement,
        PreparedBulkWrite<TEntity> prepared,
        IEnumerable<TEntity> rows,
        int count)
        where TEntity : class {
        var copy = prepared.Copy;
        var columns = copy.ArrayColumns!;
        var values = new BulkArrayColumnValues<TEntity>[columns.Length];
        for (var i = 0; i < columns.Length; i++) values[i] = columns[i].Allocate(count);

        var index = 0;
        foreach (var entity in rows) {
            if (index == count) throw SourceChanged(count);
            GuardEntity(copy, entity);
            foreach (var column in values) column.Set(index, entity);
            index++;
        }

        if (index != count) throw SourceChanged(count);

        var unnest = new StringBuilder("unnest(");
        for (var i = 0; i < values.Length; i++) {
            if (i > 0) unnest.Append(", ");
            unnest.Append(statement.AddParameter(values[i].ToParameter()));
        }

        return unnest.Append(')').ToString();

        static InvalidOperationException SourceChanged(int count) {
            return new InvalidOperationException(
                $"The source collection changed while it was read: it counted {count} entities and yielded another " +
                "number. Nothing was sent to the database.");
        }
    }

    // The read-back statement over a source of rows that carry their 1-based position in the ordinal column:
    // `source` is a parenthesized query over the arrays, or the staging table.
    //
    // Matched on a key (an upsert's match key, an insert's assigned primary key), the written rows are joined back
    // to the source on it, which the database compares as its unique index does (for the arrays, after the cast the
    // insert applies, so a numeric scale or a time's precision cannot part them):
    //
    //   WITH [s AS (source),] w AS (INSERT INTO t (cols) SELECT cols FROM s|stage [ORDER BY k[, ordinal] ON CONFLICT …]
    //        RETURNING [ctid AS elarion_row,] t.k AS elarion_k0, …, t.id AS elarion_r0, …)
    //   SELECT [DISTINCT ON (w.elarion_row)] s.ordinal, w.elarion_r0, … FROM w LEFT JOIN s|stage AS s ON s.k = w.elarion_k0 …
    //   [ORDER BY w.elarion_row, s.ordinal]
    //
    // With DoNothing two source rows may share a key: the rows go in the order of the key and then of the source, so
    // the first inserts and the second is left, and DISTINCT ON gives the written row to the first only.
    //
    // Where the database generates the key, nothing in a written row names its source row, so the statement is a
    // MERGE that inserts every row and returns the source's ordinal (PostgreSQL 17):
    //
    //   MERGE INTO t USING source|stage AS s ON false WHEN NOT MATCHED THEN INSERT (cols) VALUES (s.cols)
    //   RETURNING s.ordinal, t.id, …
    private static void AppendReadBack<TEntity>(
        BulkStatement sql,
        PreparedBulkWrite<TEntity> prepared,
        BulkReadBackPlan<TEntity> readBack,
        IReadOnlyList<string>? keyColumns,
        string source,
        bool arrays)
        where TEntity : class {
        var copy = prepared.Copy;
        var helper = prepared.SqlHelper;
        var table = copy.DelimitedTable;
        var ordinal = "s." + helper.DelimitIdentifier(BulkReadBack.OrdinalColumn);

        if (keyColumns is null) {
            sql.Append("MERGE INTO ").Append(table).Append(" USING ").Append(source)
                .Append(" AS s ON false WHEN NOT MATCHED THEN INSERT (").Append(copy.DelimitedColumnList)
                .Append(") VALUES (").Append(string.Join(", ", copy.DelimitedColumnNames.Select(c => "s." + c)))
                .Append(") RETURNING ").Append(ordinal);
            foreach (var column in readBack.Columns) sql.Append(", ").Append(table).Append(".").Append(column.DelimitedName);
            return;
        }

        var distinct = prepared.Shape.DoNothing;
        sql.Append(arrays ? $"WITH s AS {source}, w AS (" : "WITH w AS (")
            .Append("INSERT INTO ").Append(table).Append(" (").Append(copy.DelimitedColumnList).Append(") SELECT ")
            .Append(copy.DelimitedColumnList).Append(" FROM ").Append(arrays ? "s" : source);
        AppendUpsertClauses(sql, prepared, tieBreak: distinct ? helper.DelimitIdentifier(BulkReadBack.OrdinalColumn) : null);

        sql.Append(" RETURNING ");
        if (distinct) sql.Append("ctid AS elarion_row, ");
        for (var i = 0; i < keyColumns.Count; i++)
            sql.Append(table).Append(".").Append(helper.DelimitIdentifier(keyColumns[i])).Append(" AS elarion_k")
                .Append(i.ToString(CultureInfo.InvariantCulture)).Append(", ");
        for (var i = 0; i < readBack.Columns.Length; i++) {
            if (i > 0) sql.Append(", ");
            sql.Append(table).Append(".").Append(readBack.Columns[i].DelimitedName).Append(" AS elarion_r")
                .Append(i.ToString(CultureInfo.InvariantCulture));
        }

        sql.Append(") SELECT ").Append(distinct ? "DISTINCT ON (w.elarion_row) " : "").Append(ordinal);
        for (var i = 0; i < readBack.Columns.Length; i++)
            sql.Append(", w.elarion_r").Append(i.ToString(CultureInfo.InvariantCulture));

        sql.Append(" FROM w LEFT JOIN ").Append(arrays ? "s" : source + " AS s").Append(" ON ");
        for (var i = 0; i < keyColumns.Count; i++) {
            if (i > 0) sql.Append(" AND ");
            var column = "s." + helper.DelimitIdentifier(keyColumns[i]);
            // The arrays are typed by the column's type without its facets; the insert casts to the column's type.
            if (arrays) {
                var property = copy.Target.Columns.First(c => c.ColumnName == keyColumns[i]).Property;
                column = $"CAST({column} AS {property.GetColumnType(copy.Target.StoreObject)})";
            }

            sql.Append(column).Append(" = w.elarion_k").Append(i.ToString(CultureInfo.InvariantCulture));
        }

        if (distinct) sql.Append(" ORDER BY w.elarion_row, ").Append(ordinal);
    }

    // Runs the read-back statement and reads every returned row into the buffer, before the caller commits; the
    // reader is disposed before anything else is sent on the connection.
    private static Task<long> ReadBackAsync<TEntity>(
        BulkCommandPipeline pipeline,
        BulkStatement statement,
        PreparedBulkWrite<TEntity> prepared,
        BulkReadBackBuffer<TEntity> buffer,
        CancellationToken cancellationToken)
        where TEntity : class {
        return TranslateKeyTwiceAsync(prepared, async () => {
            await using var reader = await pipeline.ExecuteReaderAsync(statement, cancellationToken).ConfigureAwait(false);
            var rows = reader.DbDataReader;
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false)) buffer.Read(rows);
            return buffer.Rows;
        });
    }

    // A key the rows are matched on must hold a value in every instance: a null never equals another, so the written
    // row could not be found again. Checked before the connection is used.
    private static void EnsureMatchable<TEntity>(
        PreparedBulkWrite<TEntity> prepared,
        BulkReadBackPlan<TEntity> readBack,
        TEntity[] instances,
        IReadOnlyList<string>? keyColumns)
        where TEntity : class {
        foreach (var instance in instances) GuardEntity(prepared.Copy, instance);
        if (keyColumns is null) return;

        foreach (var column in keyColumns) {
            if (readBack.NullCheck(column) is not { } isNull) continue;

            for (var i = 0; i < instances.Length; i++)
                if (isNull(instances[i]))
                    throw new InvalidOperationException(
                        $"The read-back of '{prepared.Copy.Target.EntityType.DisplayName()}' matches each written row to " +
                        $"its instance on ({string.Join(", ", keyColumns)}), and the instance at position {i} holds " +
                        $"null in '{column}', which matches nothing. Give every instance a key, or write it with the " +
                        "plain verb, which reads nothing back. Nothing was sent to the database.");
        }
    }

    // A transaction of the call's own when the context has none. It is begun on the provider's connection and handed to
    // the context, so the pipeline's commands run in it as in the context's own transaction. A begin through EF Core would
    // be refused on a context on the SQL session (ADR-0303), and this package does not know the session: it stands alone.
    // A retrying execution strategy does not refuse the transaction: the strategy refuses one it does not wrap only for
    // the operations it runs (SaveChanges, queries), and none of the call's commands runs through it. Under an ambient
    // System.Transactions scope or an enlisted transaction the connection is in a transaction already.
    private static async Task<OwnTransaction?> BeginOwnTransactionAsync(
        BulkCommandPipeline pipeline,
        CancellationToken cancellationToken) {
        var connection = pipeline.Connection;
        if (connection.CurrentTransaction is not null ||
            connection is ITransactionEnlistmentManager { EnlistedTransaction: not null } ||
            System.Transactions.Transaction.Current is not null)
            return null;

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        DbTransaction? transaction = null;
        try {
            transaction = await connection.DbConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var joined = await connection.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            return new OwnTransaction(connection, transaction, joined!);
        }
        catch {
            if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Disposing it gives the context back as it was: without a transaction, and with the connection opened as often as
    // before. A transaction that was not committed rolls back.
    private sealed class OwnTransaction(
        IRelationalConnection connection, DbTransaction transaction, IDbContextTransaction joined) : IAsyncDisposable {
        public Task CommitAsync(CancellationToken cancellationToken) {
            return joined.CommitAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync() {
            // EF Core does not own a transaction it was handed: disposing its side only lets go of it.
            await joined.DisposeAsync().ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // In one transaction: the staging table (with the ordinal column for a read-back), the COPY into it, the statement
    // `fromStage` sends from it, and its drop.
    private static async Task<long> StagedAsync<TEntity>(
        BulkCommandPipeline pipeline,
        PreparedBulkWrite<TEntity> prepared,
        Func<NpgsqlBinaryImporter, Task> writeRows,
        bool withOrdinal,
        Func<string, Task<long>> fromStage,
        CancellationToken cancellationToken)
        where TEntity : class {
        var copy = prepared.Copy;
        // Random (v4), not time-ordered: two staged writes on one session must never collide on the name, and
        // the name is never persisted or indexed, so v7's ordering buys nothing here.
#pragma warning disable ELID001 // The name must be random; see above.
        var stage = prepared.SqlHelper.DelimitIdentifier("elarion_bulk_" + Guid.NewGuid().ToString("N"));
#pragma warning restore ELID001

        // A transaction of the call's own when the context has none, so the four statements are one unit.
        var own = await BeginOwnTransactionAsync(pipeline, cancellationToken).ConfigureAwait(false);
        try {
            // CREATE TABLE AS gives every column the target's exact type (domains, enums, facets) without composing
            // store-type strings; ON COMMIT DROP and the explicit drop below keep nothing behind. A read-back's rows
            // carry their position in the source as one more column.
            var ordinal = prepared.SqlHelper.DelimitIdentifier(BulkReadBack.OrdinalColumn);
            await pipeline.ExecuteNonQueryAsync(new BulkStatement(
                    $"CREATE TEMP TABLE {stage} ON COMMIT DROP AS SELECT {copy.DelimitedColumnList}" +
                    (withOrdinal ? $", 0::bigint AS {ordinal}" : "") + $" FROM {copy.DelimitedTable} WITH NO DATA"),
                cancellationToken).ConfigureAwait(false);

            // The COPY into the staging table is the one statement past the pipeline: EF Core has no command for it.
            await using (var importer = await pipeline.DbConnection
                             .BeginBinaryImportAsync(
                                 $"COPY {stage} ({copy.DelimitedColumnList}{(withOrdinal ? ", " + ordinal : "")}) " +
                                 "FROM STDIN (FORMAT BINARY)",
                                 cancellationToken)
                             .ConfigureAwait(false)) {
                ApplyTimeout(importer, pipeline);
                await writeRows(importer).ConfigureAwait(false);
                await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            var written = await fromStage(stage).ConfigureAwait(false);

            // Dropped now as well as at commit, so a caller's long transaction does not collect staging tables.
            await pipeline.ExecuteNonQueryAsync(new BulkStatement($"DROP TABLE {stage}"), cancellationToken)
                .ConfigureAwait(false);

            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
            return written;
        }
        catch (Exception failure) when (own is null && failure is not PostgresException) {
            // Inside the caller's transaction, after a failure on our side (the source threw): best effort, so the
            // caller's transaction does not keep the table if it goes on. When the database refused a statement,
            // the transaction is aborted: a drop could only fail, and be logged as a failed command, and the table
            // goes with the caller's rollback. A transaction of our own needs nothing: its rollback below takes the
            // table with it.
            await TryDropAsync(pipeline, stage).ConfigureAwait(false);
            throw;
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task TryDropAsync(BulkCommandPipeline pipeline, string stage) {
        try {
            // CancellationToken.None: cleanup after a cancelled or failed call must still run. Through the pipeline
            // like every other statement; if the transaction is aborted after all, it fails and is swallowed.
            await pipeline.ExecuteNonQueryAsync(new BulkStatement($"DROP TABLE IF EXISTS {stage}"),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) {
            // Intentionally swallowed: cleanup only; the original failure is the signal.
        }
    }

    // " ORDER BY k ON CONFLICT (k) [WHERE filter] DO NOTHING" or "… DO UPDATE SET c = EXCLUDED.c, … [WHERE cond]";
    // nothing for an insert. The rows go in the order of the match key, so two upserts of the same keys lock them in
    // the same order and cannot deadlock each other (FR-023). The conflict target is always the match key, never a
    // bare ON CONFLICT: a conflict on another unique constraint stays an error. A constant of an assignment or the
    // condition becomes a positional parameter after the ones the statement already has. A row the condition turns
    // down is neither updated nor inserted, and not counted (FR-018).
    // With a tie-break (a read-back's ordinal column), rows of the same key go in the order of the source, so with
    // DO NOTHING the first of them is the one inserted.
    private static void AppendUpsertClauses<TEntity>(BulkStatement sql, PreparedBulkWrite<TEntity> prepared, string? tieBreak)
        where TEntity : class {
        var shape = prepared.Shape;
        if (shape.Verb == BulkWriteVerb.Insert) return;

        var sqlHelper = prepared.SqlHelper;
        var matchColumns = string.Join(", ", shape.MatchColumns.Select(c => sqlHelper.DelimitIdentifier(c)));
        sql.Append(" ORDER BY ").Append(matchColumns);
        if (tieBreak is not null) sql.Append(", ").Append(tieBreak);
        sql.Append(" ON CONFLICT (").Append(matchColumns).Append(")");
        if (shape.ConflictFilter is { } filter) sql.Append(" WHERE ").Append(filter);

        if (shape.DoNothing) {
            sql.Append(" DO NOTHING");
            return;
        }

        sql.Append(" DO UPDATE SET ");
        for (var i = 0; i < shape.Assignments.Count; i++) {
            var assignment = shape.Assignments[i];
            if (i > 0) sql.Append(", ");
            sql.Append(sqlHelper.DelimitIdentifier(assignment.Column)).Append(" = ").Append(assignment.Value);
        }

        if (shape.Condition is { } condition) sql.Append(" WHERE ").Append(condition);
    }

    // The writing statement of the arrays and the staged mechanism. PostgreSQL refuses to update one row twice in
    // one statement; for an upsert that is a match key twice in the source, which the caller has to resolve.
    private static Task<long> ExecuteWriteAsync<TEntity>(
        BulkCommandPipeline pipeline,
        BulkStatement statement,
        PreparedBulkWrite<TEntity> prepared,
        CancellationToken cancellationToken)
        where TEntity : class {
        return TranslateKeyTwiceAsync(prepared,
            async () => (long)await pipeline.ExecuteNonQueryAsync(statement, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<long> TranslateKeyTwiceAsync<TEntity>(
        PreparedBulkWrite<TEntity> prepared,
        Func<Task<long>> write)
        where TEntity : class {
        try {
            return await write().ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.CardinalityViolation &&
                                                   prepared.Shape is { Verb: BulkWriteVerb.Upsert, DoNothing: false }) {
            throw new InvalidOperationException(
                $"The source of the upsert of '{prepared.Copy.Target.EntityType.DisplayName()}' holds a match key " +
                $"({string.Join(", ", prepared.Shape.MatchColumns)}) twice, and an upsert updates a stored row once. " +
                "Remove the duplicates from the source, keeping the row that should win. Nothing was stored.",
                exception);
        }
    }

    // Whether the table's row-level security applies to the connection's role, asked of the database on every call
    // that needs it and not remembered (FR-035): the role in force can change between two calls, and the check is
    // the pipeline command that lets an interceptor set the session's state before a COPY.
    private static async Task<bool> RowSecurityAppliesAsync(
        BulkCommandPipeline pipeline,
        string delimitedTable,
        CancellationToken cancellationToken) {
        var statement = new BulkStatement("SELECT row_security_active(");
        statement.Append(statement.AddParameter(new NpgsqlParameter<string> { TypedValue = delimitedTable }))
            .Append("::regclass)");
        return (bool)(await pipeline.ExecuteScalarAsync(statement, cancellationToken).ConfigureAwait(false))!;
    }

    // The pipeline applies the context's command timeout to its commands; the importer is not one of them.
    private static void ApplyTimeout(NpgsqlBinaryImporter importer, BulkCommandPipeline pipeline) {
        if (pipeline.Connection.CommandTimeout is { } seconds) importer.Timeout = TimeSpan.FromSeconds(seconds);
    }

    private static async Task<bool> OpenConnectionAsync(DatabaseFacade database, CancellationToken cancellationToken) {
        if (database.GetDbConnection().State == ConnectionState.Open) return false;

        await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task WriteRowsAsync<TEntity>(
        NpgsqlBinaryImporter importer,
        BulkCopyPlan<TEntity> plan,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken)
        where TEntity : class {
        using var rows = entities.GetEnumerator();
        if (rows.MoveNext()) await WriteRowsAsync(importer, plan, rows, cancellationToken).ConfigureAwait(false);
    }

    // The rows' enumerator already stands on the first row: the caller moved it there to tell an empty source.
    private static async Task WriteRowsAsync<TEntity>(
        NpgsqlBinaryImporter importer,
        BulkCopyPlan<TEntity> plan,
        IEnumerator<TEntity> rows,
        CancellationToken cancellationToken)
        where TEntity : class {
        do {
            var entity = rows.Current;
            GuardEntity(plan, entity);
            await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            foreach (var writer in plan.ColumnWriters)
                await writer(importer, entity, cancellationToken).ConfigureAwait(false);
        } while (rows.MoveNext());
    }

    private static async Task WriteRowsAsync<TEntity>(
        NpgsqlBinaryImporter importer,
        BulkCopyPlan<TEntity> plan,
        IAsyncEnumerator<TEntity> rows,
        CancellationToken cancellationToken)
        where TEntity : class {
        do {
            var entity = rows.Current;
            GuardEntity(plan, entity);
            await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            foreach (var writer in plan.ColumnWriters)
                await writer(importer, entity, cancellationToken).ConfigureAwait(false);
        } while (await rows.MoveNextAsync().ConfigureAwait(false));
    }

    // A read-back's rows, each followed by its 1-based position in the source, the ordinal its returned row carries.
    private static async Task WriteRowsWithOrdinalAsync<TEntity>(
        NpgsqlBinaryImporter importer,
        BulkCopyPlan<TEntity> plan,
        TEntity[] rows,
        CancellationToken cancellationToken)
        where TEntity : class {
        for (var i = 0; i < rows.Length; i++) {
            var entity = rows[i];
            GuardEntity(plan, entity);
            await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            foreach (var writer in plan.ColumnWriters)
                await writer(importer, entity, cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(i + 1L, NpgsqlDbType.Bigint, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void GuardEntity<TEntity>(BulkCopyPlan<TEntity> plan, TEntity? entity)
        where TEntity : class {
        if (entity is null) throw new ArgumentException("The entity sequence contains a null element.");

        if (plan.RequiresExactRuntimeType && entity.GetType() != typeof(TEntity))
            throw new NotSupportedException(
                $"Bulk insert into '{typeof(TEntity).Name}' encountered an instance of the derived type '{entity.GetType().Name}', " +
                "whose additional columns the insert would silently drop. Insert derived instances through their own set.");
    }

    private sealed record PreparedBulkWrite<TEntity>(
        BulkCopyPlan<TEntity> Copy,
        BulkWriteShape Shape,
        ISqlGenerationHelper SqlHelper)
        where TEntity : class;

    private sealed class ForcedMechanism(DbContext context, BulkWriteMechanism mechanism) : IDisposable {
        public BulkWriteMechanism Mechanism => mechanism;

        public void Dispose() {
            Forced.Remove(context);
        }
    }
}
