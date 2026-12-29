using Elarion.Migrations;

namespace Elarion.Sql.PostgreSql.Search;

/// <summary>
/// The migration stream of search (ADR-0319): the function that folds what <c>SearchPageAsync</c> compares, with a history
/// of its own, <c>elarion_search_schema_history</c>. It runs before every other stream, because any migration of a module or
/// of the application may add a column over the function.
/// </summary>
internal static class SearchMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlSearch</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Search",
        HistoryTableName = "elarion_search_schema_history",
        RunsFirst = true,
        Scopes = [new MigrationStreamScope(typeof(SearchMigrations).Assembly, typeof(SearchMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1, and the only one of this function: applications store what it answers, and a changed function leaves the
/// stored texts as they were without an error. Another folding is another function, which an application chooses in a
/// migration of its own.
/// </summary>
/// <remarks>
/// <c>RETURN</c> instead of a quoted body lets PostgreSQL record what the function depends on. The text starts with a space,
/// so that a space and a prefix find the start of every word.
/// </remarks>
internal sealed class SearchTextFunctionMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the search text function";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            """
            CREATE FUNCTION elarion_search_text(input text) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
              RETURN ' ' || btrim(regexp_replace(
                       replace(replace(replace(replace(translate(
                         lower(regexp_replace(normalize(input, NFD), '[\u0300-\u036f]', '', 'g')),
                         'øłđðıς', 'olddiσ'), 'ß', 'ss'), 'æ', 'ae'), 'œ', 'oe'), 'þ', 'th'),
                       '[^[:alnum:]]+', ' ', 'g'));
            """,
            cancellationToken);
    }
}
