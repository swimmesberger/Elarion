using System.Text;
using Elarion.Abstractions.Paging;
using Elarion.Paging;

namespace Elarion.Sql;

/// <summary>
/// Pages a hand-written statement on the SQL session (spec 0031, ADR-0158): an offset page with its total, or a keyset
/// page with its cursors, in the same <see cref="OffsetPage{T}"/> and <see cref="Page{T}"/> envelopes the EF Core tier
/// returns, read from the same request contracts. The handler writes its query as it would without paging — one
/// <c>SELECT</c> with its filter, no <c>ORDER BY</c>, <c>LIMIT</c> or <c>OFFSET</c> — and the call reads it as a
/// derived table: it orders by the columns a <see cref="SqlSortMap{T}"/> maps the request's sort to, seeks past a
/// cursor, limits the rows, and counts with the same text.
/// </summary>
/// <remarks>
/// <para>
/// Nothing of the request reaches the statement as text: the sort is mapped to generated columns, and the page, the
/// size and a cursor's values are bound as parameters. A size above <c>maxSize</c> is clamped to it, and a size below
/// 1 is replaced by <see cref="PageSize.Fallback"/>, as on the EF Core tier.
/// </para>
/// <para>
/// The statement's columns are the record's, as its mapper reads them, so the columns a sort names are in it. A
/// statement that orders or limits its own rows is still read as a derived table; its order is not the page's.
/// </para>
/// <para>
/// A statement passed as a fixed-text interpolated string is described in the schema snapshot like the statement of
/// any other query (ADR-0168): as the derived-table read the call runs, <c>SELECT * FROM (…) AS elarion_page</c> for a
/// page and <c>SELECT count(*) FROM (…) AS elarion_count</c> for a count, and a page's result is checked against the
/// record. The order, the seek and the limit a request adds are not described: they name only the record's sortable
/// columns, which that check finds in the result, and parameters.
/// </para>
/// </remarks>
public static class SqlPagingExtensions {
    // The derived-table reads every paging call starts with. The SQL generator writes the same text around a paging
    // call's fixed-text statement to describe it in the schema snapshot (ADR-0168), so a change here changes the
    // descriptions every application has committed: keep both in step (SqlRecordMapperGenerator.Statements.cs).
    internal const string PagePrefix = "SELECT * FROM (\n";
    internal const string PageSuffix = "\n) AS elarion_page";
    internal const string CountPrefix = "SELECT count(*) FROM (\n";
    internal const string CountSuffix = "\n) AS elarion_count";

    /// <summary>
    /// Reads one numbered page of <paramref name="sql"/> with the total number of its rows: the statement counted, then
    /// ordered by <paramref name="sort"/> as the request's <see cref="IOffsetPageRequest.Sort"/> names it (the default
    /// key when it names none or one the map does not allow), skipped to the requested page and limited to its size. On
    /// PostgreSQL both statements are sent in one round trip.
    /// </summary>
    /// <param name="session">The session the statements run on.</param>
    /// <param name="sql">The query: one <c>SELECT</c> of the record's columns, with no order, limit or offset.</param>
    /// <param name="request">The page (1-based), its size and the sort.</param>
    /// <param name="sort">The allowed sort keys and the columns they order by.</param>
    /// <param name="maxSize">The largest page the call reads.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <typeparam name="T">The record each row maps to.</typeparam>
    /// <example>
    /// <code>
    /// if (Sort.Validate(query.Sort) is { } badSort) return badSort;
    /// var page = await db.QueryOffsetPageAsync&lt;Order&gt;(
    ///     $"{Order.Select} WHERE customer_id = {query.CustomerId}", query, Sort, maxSize: 100, ct);
    /// return page.Map(order =&gt; new OrderItem(order.Id, order.Status));
    /// </code>
    /// </example>
    public static async Task<OffsetPage<T>> QueryOffsetPageAsync<T>(
        this ISqlStatementSession session,
        SqlStatement sql,
        IOffsetPageRequest request,
        SqlSortMap<T> sort,
        int maxSize = PageSize.DefaultMax,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sort);
        sql.EnsureBuilt();

        var size = PageSize.Normalize(request.Size, maxSize);
        var page = request.Page < 1 ? 1 : request.Page;
        // In long: a hostile page number near int.MaxValue lands past the data instead of wrapping negative.
        var offset = (long)(page - 1) * size;
        var order = sort.Resolve(request.Sort);

        var rows = OffsetStatement(sql, order, size, offset);
        long total;
        List<T> items;
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (SqlBatch.IsSentAsOne(session, connection)) {
            // One round trip for both (ADR-0263), which outweighs the page's statement an empty list would not need.
            var batch = session.CreateBatch();
            var counted = batch.QueryValue<long>(CountStatement(sql));
            var read = batch.Query<T>(rows);
            await batch.RunAsync(cancellationToken).ConfigureAwait(false);
            (total, items) = (counted.Value, read.Value);
        }
        else {
            total = await session.QueryCountAsync(sql, cancellationToken).ConfigureAwait(false);
            // An empty list needs no second statement; a page past the end still runs it, as a hand-written pair would.
            items = total == 0 ? [] : await session.QueryAsync<T>(rows, cancellationToken).ConfigureAwait(false);
        }

        return new OffsetPage<T> {
            Items = items,
            Page = page,
            Size = size,
            Total = (int)Math.Min(total, int.MaxValue),
            HasPrevious = page > 1,
            HasNext = offset + items.Count < total
        };
    }

    /// <inheritdoc cref="QueryOffsetPageAsync{T}(ISqlStatementSession, SqlStatement, IOffsetPageRequest, SqlSortMap{T}, int, CancellationToken)"/>
    public static Task<OffsetPage<T>> QueryOffsetPageAsync<T>(
        this ISqlStatementSession session,
        SqlInterpolatedStringHandler sql,
        IOffsetPageRequest request,
        SqlSortMap<T> sort,
        int maxSize = PageSize.DefaultMax,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryOffsetPageAsync(new SqlStatement(sql), request, sort, maxSize, cancellationToken);
    }

    /// <summary>
    /// Reads one numbered page of <paramref name="sql"/> with its total, at most <see cref="PageSize.DefaultMax"/> rows:
    /// <c>QueryOffsetPageAsync(sql, request, sort, ct)</c>.
    /// </summary>
    /// <inheritdoc cref="QueryOffsetPageAsync{T}(ISqlStatementSession, SqlStatement, IOffsetPageRequest, SqlSortMap{T}, int, CancellationToken)"/>
    public static Task<OffsetPage<T>> QueryOffsetPageAsync<T>(
        this ISqlStatementSession session,
        SqlStatement sql,
        IOffsetPageRequest request,
        SqlSortMap<T> sort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryOffsetPageAsync(sql, request, sort, PageSize.DefaultMax, cancellationToken);
    }

    /// <inheritdoc cref="QueryOffsetPageAsync{T}(ISqlStatementSession, SqlStatement, IOffsetPageRequest, SqlSortMap{T}, CancellationToken)"/>
    public static Task<OffsetPage<T>> QueryOffsetPageAsync<T>(
        this ISqlStatementSession session,
        SqlInterpolatedStringHandler sql,
        IOffsetPageRequest request,
        SqlSortMap<T> sort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryOffsetPageAsync(new SqlStatement(sql), request, sort, PageSize.DefaultMax, cancellationToken);
    }

    /// <summary>
    /// Reads one keyset page of <paramref name="sql"/>: the statement ordered by <paramref name="sort"/>, seeked past
    /// the request's <see cref="IKeysetPageRequest.After"/> cursor (or before its <see cref="IKeysetPageRequest.Before"/>
    /// cursor), and limited to the page's size plus one row, which tells whether a further page exists. The page's
    /// <see cref="Page{T}.StartCursor"/> and <see cref="Page{T}.EndCursor"/> carry the sort columns' values of its first
    /// and last row, so the next request seeks without reading a reference row.
    /// </summary>
    /// <param name="session">The session the statement runs on.</param>
    /// <param name="sql">The query: one <c>SELECT</c> of the record's columns, with no order, limit or offset.</param>
    /// <param name="request">The cursors and the size.</param>
    /// <param name="sort">The allowed sort keys and the columns they order by.</param>
    /// <param name="requestedSort">
    /// The sort the request names, when the list lets a person choose one; <see langword="null"/> for the default key.
    /// A cursor belongs to the sort it was read with: a cursor of another sort is refused.
    /// </param>
    /// <param name="maxSize">The largest page the call reads.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <typeparam name="T">The record each row maps to.</typeparam>
    /// <exception cref="MalformedCursorException">
    /// The cursor is malformed, or was read with another sort, another record or another column type. It is a client
    /// error, never a silent first page; answer it as a validation error.
    /// </exception>
    /// <remarks>
    /// The order must be unique for a keyset page to visit every row once: end the sort keys' tiebreakers with the
    /// record's key. A cursor carries the boundary row's values in the clear; it is not a security boundary, so keep
    /// the statement's own filter for what the caller may see.
    /// </remarks>
    public static async Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlStatement sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        string? requestedSort = null,
        int maxSize = PageSize.DefaultMax,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sort);
        sql.EnsureBuilt();

        var size = PageSize.Normalize(request.Size, maxSize);
        var backward = !string.IsNullOrEmpty(request.Before) && string.IsNullOrEmpty(request.After);
        var forward = !backward;
        var cursor = backward ? request.Before : request.After;
        var pagedFromCursor = !string.IsNullOrEmpty(cursor);
        var order = sort.Resolve(requestedSort);
        var tag = CursorTag(order);

        var seek = pagedFromCursor ? Decode(cursor!, order, tag) : null;
        var rows = await session.QueryAsync<T>(KeysetStatement(sql, order, forward, seek, size + 1), cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > size;
        if (hasMore) rows.RemoveRange(size, rows.Count - size);
        // A backward page is read in reversed order; the caller gets it in the sort's order.
        if (backward) rows.Reverse();
        if (rows.Count == 0) return Page<T>.Empty;

        return new Page<T> {
            Items = rows,
            StartCursor = Encode(rows[0], order, tag),
            EndCursor = Encode(rows[^1], order, tag),
            HasNext = forward ? hasMore : pagedFromCursor,
            HasPrevious = backward ? hasMore : pagedFromCursor
        };
    }

    /// <inheritdoc cref="QueryKeysetPageAsync{T}(ISqlStatementSession, SqlStatement, IKeysetPageRequest, SqlSortMap{T}, string?, int, CancellationToken)"/>
    public static Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlInterpolatedStringHandler sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        string? requestedSort = null,
        int maxSize = PageSize.DefaultMax,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryKeysetPageAsync(new SqlStatement(sql), request, sort, requestedSort, maxSize,
            cancellationToken);
    }

    /// <summary>
    /// Reads one keyset page of <paramref name="sql"/> in the sort's default key, at most
    /// <see cref="PageSize.DefaultMax"/> rows: <c>QueryKeysetPageAsync(sql, request, sort, ct)</c>.
    /// </summary>
    /// <inheritdoc cref="QueryKeysetPageAsync{T}(ISqlStatementSession, SqlStatement, IKeysetPageRequest, SqlSortMap{T}, string?, int, CancellationToken)"/>
    public static Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlStatement sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryKeysetPageAsync(sql, request, sort, null, PageSize.DefaultMax, cancellationToken);
    }

    /// <inheritdoc cref="QueryKeysetPageAsync{T}(ISqlStatementSession, SqlStatement, IKeysetPageRequest, SqlSortMap{T}, CancellationToken)"/>
    public static Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlInterpolatedStringHandler sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryKeysetPageAsync(new SqlStatement(sql), request, sort, null, PageSize.DefaultMax,
            cancellationToken);
    }

    /// <summary>
    /// Reads one keyset page of <paramref name="sql"/> in the sort the request names, at most
    /// <see cref="PageSize.DefaultMax"/> rows: <c>QueryKeysetPageAsync(sql, request, sort, query.Sort, ct)</c>.
    /// </summary>
    /// <inheritdoc cref="QueryKeysetPageAsync{T}(ISqlStatementSession, SqlStatement, IKeysetPageRequest, SqlSortMap{T}, string?, int, CancellationToken)"/>
    public static Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlStatement sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        string? requestedSort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryKeysetPageAsync(sql, request, sort, requestedSort, PageSize.DefaultMax, cancellationToken);
    }

    /// <inheritdoc cref="QueryKeysetPageAsync{T}(ISqlStatementSession, SqlStatement, IKeysetPageRequest, SqlSortMap{T}, string?, CancellationToken)"/>
    public static Task<Page<T>> QueryKeysetPageAsync<T>(
        this ISqlStatementSession session,
        SqlInterpolatedStringHandler sql,
        IKeysetPageRequest request,
        SqlSortMap<T> sort,
        string? requestedSort,
        CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.QueryKeysetPageAsync(new SqlStatement(sql), request, sort, requestedSort, PageSize.DefaultMax,
            cancellationToken);
    }

    /// <summary>
    /// Counts the rows of <paramref name="sql"/>, read as a derived table: the total of a list, with the same text and
    /// parameters as the statement that reads its page. A keyset list that shows a total sets it on its page with
    /// <c>page with { Total = … }</c>.
    /// </summary>
    /// <param name="session">The session the statement runs on.</param>
    /// <param name="sql">The query whose rows are counted.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    public static async Task<long> QueryCountAsync(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sql);
        sql.EnsureBuilt();
        return await session.QueryValueAsync<long>(CountStatement(sql), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryCountAsync(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<long> QueryCountAsync(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return session.QueryCountAsync(new SqlStatement(sql), cancellationToken);
    }

    // SELECT count(*) FROM (<sql>) AS elarion_count.
    private static SqlStatement CountStatement(SqlStatement sql) {
        return Wrap(sql, CountPrefix, CountSuffix, 0);
    }

    // SELECT * FROM (<sql>) AS elarion_page ORDER BY … LIMIT @size OFFSET @offset. The line breaks around the statement
    // keep a line comment at its end from swallowing the closing parenthesis.
    private static SqlStatement OffsetStatement<T>(SqlStatement sql, SqlSortMap<T>.SqlOrder order, int size, long offset) {
        var segments = new List<SqlSegment>(8);
        segments.Add(SqlSegment.OfLiteral(PagePrefix));
        sql.AddAsSegmentTo(segments);
        segments.Add(SqlSegment.OfLiteral(PageSuffix + " ORDER BY " + OrderBy(order, reverse: false) + " LIMIT "));
        segments.Add(SqlSegment.OfValue(size));
        segments.Add(SqlSegment.OfLiteral(" OFFSET "));
        segments.Add(SqlSegment.OfValue(offset));
        return new SqlStatement(segments, 96, 2);
    }

    // SELECT * FROM (<sql>) AS elarion_page [WHERE <seek>] ORDER BY … LIMIT @limit, in the order the page is read: the
    // sort's for a forward page, every direction reversed for a backward one.
    private static SqlStatement KeysetStatement<T>(
        SqlStatement sql, SqlSortMap<T>.SqlOrder order, bool forward, object[]? seek, int limit) {
        var terms = order.Terms;
        var segments = new List<SqlSegment>(8 + (seek?.Length ?? 0) * 4);
        segments.Add(SqlSegment.OfLiteral(PagePrefix));
        sql.AddAsSegmentTo(segments);
        segments.Add(SqlSegment.OfLiteral(PageSuffix));
        if (seek is not null) AppendSeek(segments, terms, forward, seek);

        segments.Add(SqlSegment.OfLiteral(" ORDER BY " + OrderBy(order, reverse: !forward) + " LIMIT "));
        segments.Add(SqlSegment.OfValue(limit));
        return new SqlStatement(segments, 128, 1 + (seek?.Length ?? 0));
    }

    // The rows after the cursor in the read order. One direction throughout is one row-value comparison, which an index
    // on the columns serves on PostgreSQL and SQLite alike; mixed directions expand to the lexicographic disjunction.
    private static void AppendSeek<T>(List<SqlSegment> segments, SqlOrderTerm<T>[] terms, bool forward, object[] seek) {
        var firstDescending = terms[0].Descending != !forward;
        var uniform = true;
        foreach (var term in terms)
            if ((term.Descending != !forward) != firstDescending)
                uniform = false;

        if (uniform) {
            var comparison = firstDescending ? " < " : " > ";
            if (terms.Length == 1) {
                segments.Add(SqlSegment.OfLiteral(" WHERE " + terms[0].Column.ColumnName + comparison));
                segments.Add(SqlSegment.OfValue(seek[0]));
                return;
            }

            var columns = new StringBuilder(" WHERE (");
            for (var i = 0; i < terms.Length; i++) columns.Append(i == 0 ? "" : ", ").Append(terms[i].Column.ColumnName);
            segments.Add(SqlSegment.OfLiteral(columns.Append(')').Append(comparison).Append('(').ToString()));
            for (var i = 0; i < terms.Length; i++) {
                if (i > 0) segments.Add(SqlSegment.OfLiteral(", "));
                segments.Add(SqlSegment.OfValue(seek[i]));
            }

            segments.Add(SqlSegment.OfLiteral(")"));
            return;
        }

        // (a > @a) OR (a = @a AND b < @b) OR (a = @a AND b = @b AND c > @c) …
        segments.Add(SqlSegment.OfLiteral(" WHERE ("));
        for (var i = 0; i < terms.Length; i++) {
            segments.Add(SqlSegment.OfLiteral(i == 0 ? "(" : " OR ("));
            for (var j = 0; j < i; j++) {
                segments.Add(SqlSegment.OfLiteral(terms[j].Column.ColumnName + " = "));
                segments.Add(SqlSegment.OfValue(seek[j]));
                segments.Add(SqlSegment.OfLiteral(" AND "));
            }

            var descending = terms[i].Descending != !forward;
            segments.Add(SqlSegment.OfLiteral(terms[i].Column.ColumnName + (descending ? " < " : " > ")));
            segments.Add(SqlSegment.OfValue(seek[i]));
            segments.Add(SqlSegment.OfLiteral(")"));
        }

        segments.Add(SqlSegment.OfLiteral(")"));
    }

    // A sort column is never nullable (ADR-0168 keeps ADR-0158's rule), so the terms leave the null order to the
    // database, and render as SqlOrderBy's do.
    private static string OrderBy<T>(SqlSortMap<T>.SqlOrder order, bool reverse) {
        var builder = new StringBuilder();
        foreach (var term in order.Terms) {
            if (builder.Length > 0) builder.Append(", ");
            SqlOrderBy.AppendTerm(builder, term.Column.ColumnName, term.Descending != reverse, SqlNullOrder.Default);
        }

        return builder.ToString();
    }

    private static SqlStatement Wrap(SqlStatement sql, string prefix, string suffix, int values) {
        var segments = new List<SqlSegment>(3) { SqlSegment.OfLiteral(prefix) };
        sql.AddAsSegmentTo(segments);
        segments.Add(SqlSegment.OfLiteral(suffix));
        return new SqlStatement(segments, prefix.Length + suffix.Length + 64, values);
    }

    private static string Encode<T>(T row, SqlSortMap<T>.SqlOrder order, uint tag) {
        var writer = new CursorWriter(tag);
        foreach (var term in order.Terms) term.Column.Write(row, writer);

        return writer.ToCursor();
    }

    private static object[] Decode<T>(string cursor, SqlSortMap<T>.SqlOrder order, uint tag) {
        if (!CursorReader.TryCreate(cursor, tag, out var reader)) throw new MalformedCursorException();

        var values = new object[order.Terms.Length];
        for (var i = 0; i < values.Length; i++)
            if (!order.Terms[i].Column.TryRead(ref reader, out values[i]))
                throw new MalformedCursorException();

        if (!reader.AtEnd) throw new MalformedCursorException();

        return values;
    }

    // A cursor belongs to one record, one order and one type per column: FNV-1a over their names, stable across
    // processes (string.GetHashCode is randomized per process), so a cursor of another list or sort is refused. A sort
    // that names keys of a family mixes them in too, so a cursor of field:a is refused for field:b although both may
    // order by the one column the statement computes; an order of declared keys mixes nothing more, so its cursors keep
    // the tag they always had.
    private static uint CursorTag<T>(SqlSortMap<T>.SqlOrder order) {
        var hash = 2166136261u;
        Mix(ref hash, typeof(T).FullName ?? typeof(T).Name);
        foreach (var term in order.Terms) {
            Mix(ref hash, term.Column.ColumnName);
            Mix(ref hash, term.Column.ValueTypeName);
            Mix(ref hash, term.Descending ? "d" : "a");
        }

        // One entry per requested key, empty at a declared key's position, so the position counts too.
        if (order.FamilyKeys is { } familyKeys)
            foreach (var key in familyKeys)
                Mix(ref hash, key ?? "");

        return hash;

        static void Mix(ref uint hash, string text) {
            foreach (var c in text) {
                hash = (hash ^ c) * 16777619u;
            }

            hash = (hash ^ '|') * 16777619u;
        }
    }
}
