using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.SqlMapping.Vectors;

// The recipe of docs/capabilities/search.mdx, "Texts and meaning" (spec 0166, FR-030 to FR-032). The page shows this code;
// change both together. Its vectors have 768 numbers, these have three.

/// <summary>The record, which maps neither the search columns nor the embedding.</summary>
[SqlRecord("articles")]
public sealed partial record Article {
    [SqlKey] public required Guid Id { get; init; }

    public required string OwnerId { get; init; }

    public required string Title { get; init; }

    public required string Body { get; init; }
}

/// <summary>What the job reads.</summary>
[SqlRecord]
public sealed partial record ArticleText {
    public required string Title { get; init; }

    public required string Body { get; init; }

    public required string TextHash { get; init; }
}

/// <summary>A found article.</summary>
[SqlRecord]
public sealed partial record ArticleHit {
    public required Guid Id { get; init; }

    public required string Title { get; init; }

    public required double Score { get; init; }
}

internal sealed class ArticleTables : ICodeMigration {
    public string Version => "2";

    public string Description => "Create the articles";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE articles (id uuid PRIMARY KEY, owner_id text NOT NULL, title text NOT NULL, body text NOT NULL);

            ALTER TABLE articles
                ADD COLUMN words tsvector NOT NULL GENERATED ALWAYS AS (
                    setweight(to_tsvector('english', title), 'A') || setweight(to_tsvector('english', body), 'B')) STORED,
                ADD COLUMN text_hash text NOT NULL GENERATED ALWAYS AS (md5(title || E'\n' || body)) STORED,
                ADD COLUMN embedding vector(3),
                ADD COLUMN embedding_model text;
            CREATE INDEX ix_articles_words ON articles USING gin (words);
            """, cancellationToken);
    }
}

/// <summary>Computes the embedding of an article's current text.</summary>
[Job("articles.embed", WhenWaiting = WhenWaiting.Keep)]
[JobKey("article", nameof(Command.ArticleId))]
[NoTransaction]
public sealed class EmbedArticle(ISqlSession db, IEmbeddingGenerator<string, Embedding<float>> embeddings)
    : IHandler<EmbedArticle.Command> {
    public const string Model = "example-embed-3";

    public sealed record Command(Guid ArticleId) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var text = await db.QuerySingleOrDefaultAsync<ArticleText>(
            $"SELECT title, body, text_hash FROM articles WHERE id = {command.ArticleId}", ct);
        if (text is null) return Result.Success(); // deleted while the job waited

        var embedding = await embeddings.GenerateVectorAsync($"{text.Title}\n{text.Body}", cancellationToken: ct);
        await db.ExecuteAsync(
            $"""
             UPDATE articles SET embedding = {SqlArray.Of(embedding.ToArray())}, embedding_model = {Model}
             WHERE id = {command.ArticleId} AND text_hash = {text.TextHash}
             """, ct);
        return Result.Success();
    }
}

/// <summary>Searches the caller's articles by words and by meaning.</summary>
public sealed partial class SearchArticles(
    ISqlSession db, ICurrentUser user, IEmbeddingGenerator<string, Embedding<float>> embeddings, ILogger<SearchArticles> logger)
    : IHandler<SearchArticles.Query, Result<IReadOnlyList<ArticleHit>>> {
    public sealed record Query(string Text) : IQuery;

    public async ValueTask<Result<IReadOnlyList<ArticleHit>>> HandleAsync(Query query, CancellationToken ct) {
        var embedding = await EmbedAsync(query.Text, ct);
        return await db.RunAsync(ByWordsAndMeaning(user.UserId, query.Text, embedding), ct);
    }

    // The words answer alone when the service is late or down.
    private async Task<float[]?> EmbedAsync(string text, CancellationToken ct) {
        try {
            var embedding = await embeddings.GenerateVectorAsync(text, cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(1), ct);
            return embedding.ToArray();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) {
            logger.LogWarning(ex, "The search answers without meaning");
            return null;
        }
    }

    [SqlQuery("""
        SELECT a.id, a.title, ts_rank_cd(a.words, q)::float8 AS score
        FROM articles a, websearch_to_tsquery('english', @text) AS q
        WHERE a.owner_id = @userId AND a.words @@ q
        ORDER BY score DESC, a.id
        LIMIT 20
        """)]
    internal static partial SqlQuery<List<ArticleHit>> ByWords(string userId, string text);

    [SqlQuery("""
        SELECT a.id, a.title, a.embedding <=> @embedding::vector AS score
        FROM articles a
        WHERE a.owner_id = @userId AND a.embedding IS NOT NULL
        ORDER BY score, a.id
        LIMIT 20
        """)]
    internal static partial SqlQuery<List<ArticleHit>> ByMeaning(string userId, float[] embedding);

    [SqlQuery("""
        WITH visible AS NOT MATERIALIZED (
          SELECT * FROM articles a WHERE a.owner_id = @userId),
        by_words AS (
          SELECT id, row_number() OVER (ORDER BY ts_rank_cd(words, q) DESC, id) AS place
          FROM visible, websearch_to_tsquery('english', @text) AS q
          WHERE words @@ q
          ORDER BY place LIMIT 50),
        by_meaning AS (
          SELECT id, row_number() OVER (ORDER BY distance, id) AS place
          FROM (SELECT id, embedding <=> @embedding::vector AS distance FROM visible
                WHERE embedding IS NOT NULL AND @embedding::vector IS NOT NULL
                ORDER BY distance LIMIT 50) AS nearest)
        SELECT a.id, a.title, sum(1.0 / (60 + hit.place))::float8 AS score
        FROM (SELECT * FROM by_words UNION ALL SELECT * FROM by_meaning) AS hit
        JOIN visible a ON a.id = hit.id
        GROUP BY a.id, a.title
        ORDER BY score DESC, a.id
        LIMIT 20
        """)]
    internal static partial SqlQuery<List<ArticleHit>> ByWordsAndMeaning(string userId, string text, float[]? embedding);
}
