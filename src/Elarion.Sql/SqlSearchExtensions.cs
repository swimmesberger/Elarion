using System.Data.Common;
using Elarion.Abstractions.Paging;

namespace Elarion.Sql;

/// <summary>
/// Searches an application's records by parts of what a person remembers (ADR-0319): <c>mueller</c> finds "Müller
/// Straßenbau GmbH", and so do <c>strassenb</c> and <c>00017</c>, the end of its number. On PostgreSQL, over a stored text
/// column that a migration of the application adds with the function <c>elarion_search_text</c>, which
/// <c>AddElarionPostgreSqlSearch()</c> creates.
/// </summary>
public static class SqlSearchExtensions {
    private const string UndefinedFunction = "42883";

    /// <summary>
    /// Reads one numbered page of the hits of <paramref name="typed"/> with their total. Every typed word must be in the
    /// search column, as a part of a word, in any order; a word of one or two characters at the start of a word. Case,
    /// accents and punctuation make no difference. Blank text, or text without a letter or digit, answers what the statement
    /// answers without a search.
    /// </summary>
    /// <param name="session">The session the statement runs on; it must be on PostgreSQL.</param>
    /// <param name="typed">What a person typed. Each word adds a condition, so limit its length on the request.</param>
    /// <param name="column">
    /// The search column as the statement names it, <c>$"c.search"</c>, or several of them,
    /// <c>$"i.search || c.search"</c>.
    /// </param>
    /// <param name="statement">
    /// The statement for a search: one <c>SELECT</c> of the record's columns with <see cref="SqlSearch.Matches"/> in its
    /// condition, and no order, limit or offset. It also holds who may see a row and which tenant it belongs to; the page,
    /// its total and the question for similar words all read it.
    /// </param>
    /// <param name="request">The page (1-based), its size and the sort.</param>
    /// <param name="sort">The allowed sort keys; <see cref="SqlSearch.Position"/> puts the best hits first.</param>
    /// <param name="options">Similar words and the largest page; <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <typeparam name="T">The record each hit maps to.</typeparam>
    /// <exception cref="NotSupportedException">The session is not on PostgreSQL.</exception>
    /// <exception cref="InvalidOperationException">
    /// The database lacks the function <c>elarion_search_text</c>, or <c>pg_trgm</c> for
    /// <see cref="SqlSearchOptions.SimilarWords"/>.
    /// </exception>
    /// <example>
    /// <code>
    /// if (Sort.Validate(query.Sort) is { } badSort) return badSort;
    /// return await db.SearchPageAsync&lt;ClientHit&gt;(query.Search, $"c.search", s =&gt; $"""
    ///     SELECT c.id, c.number, c.name, {s.Position} AS position
    ///     FROM clients c
    ///     WHERE {ClientAccess.Allows(user, ResourceOperation.Read, "c")} AND {s.Matches}
    ///     """, query, Sort, cancellationToken: ct);
    /// </code>
    /// </example>
    public static async Task<SearchPage<T>> SearchPageAsync<T>(
        this ISqlStatementSession session,
        string? typed,
        SqlInterpolatedStringHandler column,
        Func<SqlSearch, SqlInterpolatedStringHandler> statement,
        IOffsetPageRequest request,
        SqlSortMap<T> sort,
        SqlSearchOptions? options = null,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sort);

        options ??= new SqlSearchOptions();
        var searched = new SqlStatement(column);
        var words = SqlSearch.Words(typed);

        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!SqlProviderDetection.IsNpgsql(connection))
            throw new NotSupportedException(
                $"SearchPageAsync needs PostgreSQL, but the session is on a {connection.GetType().FullName} connection: "
                + "the search column and the comparison with it are PostgreSQL's (ADR-0319).");

        try {
            var page = await ReadAsync(similar: false).ConfigureAwait(false);
            if (page.Total > 0 || !options.SimilarWords || !words.Any(SqlSearch.MayDiffer)) return Answer(page, false);

            page = await ReadAsync(similar: true).ConfigureAwait(false);
            return Answer(page, page.Total > 0);
        }
        // The function's name is in the message in every language of the server.
        catch (DbException ex) when (ex.SqlState == UndefinedFunction
                                     && ex.Message.Contains("elarion_search_text", StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                "The database has no function elarion_search_text. Register AddElarionPostgreSqlSearch() on the host and run "
                + "its migrations.", ex);
        }
        catch (DbException ex) when (ex.SqlState == UndefinedFunction
                                     && ex.Message.Contains("word_similarity", StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                "SqlSearchOptions.SimilarWords needs the extension pg_trgm, which the database lacks or keeps in a schema that "
                + "is not on the connection's search path. Run CREATE EXTENSION pg_trgm in a migration.", ex);
        }

        Task<OffsetPage<T>> ReadAsync(bool similar) {
            var search = new SqlSearch(searched, words, similar, options.SimilarWords);
            return session.QueryOffsetPageAsync(new SqlStatement(statement(search)), request, sort, options.MaxSize,
                cancellationToken);
        }

        static SearchPage<T> Answer(OffsetPage<T> page, bool similar) {
            return new SearchPage<T> {
                Items = page.Items,
                Page = page.Page,
                Size = page.Size,
                Total = page.Total,
                HasNext = page.HasNext,
                HasPrevious = page.HasPrevious,
                Similar = similar
            };
        }
    }
}
