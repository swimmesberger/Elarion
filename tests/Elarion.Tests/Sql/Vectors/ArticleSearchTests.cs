using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.SqlMapping.Vectors;

/// <summary>
/// The recipe for texts and meaning of the page "Search" (spec 0166, FR-030 to FR-032 and FR-035), with a generator that
/// answers fixed vectors. Every test has an owner of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ArticleSearchTests(VectorFixture fixture) : IClassFixture<VectorFixture> {
    private readonly string _owner = Guid.CreateVersion7().ToString();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlSession NewSession() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession(fixture.Host.GetRequiredService<ISqlDatabase>());
    }

    // What the texts mean: cooling on the first axis, money on the second, the weather on the third.
    private static float[] Meaning(string text) {
        return text switch {
            _ when text.Contains("fridge") || text.Contains("Refrigerator") => [1, 0, 0.1f],
            _ when text.Contains("nvoice") => [0, 1, 0],
            _ => [0.1f, 0.1f, 1]
        };
    }

    private async Task<Guid> WriteAsync(ISqlSession db, string title, string body, string? owner = null, bool embed = true) {
        var article = new Article { Id = Guid.CreateVersion7(), OwnerId = owner ?? _owner, Title = title, Body = body };
        await db.InsertAsync(article, Ct);
        if (embed) (await EmbedAsync(db, article.Id, new Embeddings(Meaning))).IsSuccess.Should().BeTrue();
        return article.Id;
    }

    private static async Task<Elarion.Abstractions.Result> EmbedAsync(ISqlSession db, Guid id, Embeddings embeddings) {
        return await new EmbedArticle(db, embeddings).HandleAsync(new EmbedArticle.Command(id), Ct);
    }

    private async Task<string[]> SearchAsync(ISqlSession db, string text, Embeddings? embeddings = null) {
        ICurrentUser user = new FakeCurrentUser { IsAuthenticated = true, UserId = _owner };
        var handler = new SearchArticles(db, user, embeddings ?? new Embeddings(Meaning), NullLogger<SearchArticles>.Instance);
        var result = await handler.HandleAsync(new SearchArticles.Query(text), Ct);
        return [.. result.Value.Select(static hit => hit.Title)];
    }

    private static async Task<string?> StoredAsync(ISqlSession db, Guid id) {
        return await db.QueryValueOrDefaultAsync<string>(
            $"SELECT embedding_model || ' ' || embedding::text FROM articles WHERE id = {id}", Ct);
    }

    [Fact]
    public async Task Words_FindOtherFormsOfThem_ATitleBeforeABody() {
        await using var db = NewSession();
        await WriteAsync(db, "Kitchen", "Two refrigerators and an oven", embed: false);
        await WriteAsync(db, "Refrigerator manual", "Read before use", embed: false);
        await WriteAsync(db, "Refrigerators of others", "", owner: "somebody", embed: false);

        var hits = await db.RunAsync(SearchArticles.ByWords(_owner, "refrigerator"), Ct);

        hits.Select(static hit => hit.Title).Should().Equal("Refrigerator manual", "Kitchen");
    }

    [Fact]
    public async Task Meaning_AnswersTheNearestFirst_AndEverythingElseBehind() {
        await using var db = NewSession();
        await WriteAsync(db, "Invoice rules", "Net 30");
        await WriteAsync(db, "Refrigerator manual", "Read before use");

        var hits = await db.RunAsync(SearchArticles.ByMeaning(_owner, Meaning("fridge")), Ct);

        hits.Select(static hit => hit.Title).Should().Equal("Refrigerator manual", "Invoice rules");
    }

    [Fact]
    public async Task Both_PutWhatWordsAndMeaningFindFirst() {
        await using var db = NewSession();
        await WriteAsync(db, "Refrigerator manual", "The fridge must stand level");
        await WriteAsync(db, "Fridge magnets", "Decoration", embed: false);
        await WriteAsync(db, "Invoice rules", "Net 30");

        (await SearchAsync(db, "fridge")).Should().Equal("Refrigerator manual", "Fridge magnets", "Invoice rules");
    }

    // Each part cuts its hits after the caller's rule, so a row the caller may not see takes nobody's place.
    [Fact]
    public async Task ManyHiddenArticles_TakeNobodysPlace() {
        await using var db = NewSession();
        for (var i = 0; i < 60; i++) await WriteAsync(db, $"Refrigerator {i}", "fridge fridge fridge", owner: "somebody");
        await WriteAsync(db, "Cooling", "A fridge is mentioned once");

        (await SearchAsync(db, "fridge")).Should().Equal("Cooling");
        (await db.RunAsync(SearchArticles.ByMeaning(_owner, Meaning("fridge")), Ct)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheServiceIsLateOrDown_TheWordsAnswer(bool late) {
        await using var db = NewSession();
        await WriteAsync(db, "Refrigerator manual", "Read before use");
        await WriteAsync(db, "Invoice rules", "Net 30");
        var service = new Embeddings(late
            ? static async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return []; }
            : static (_, _) => throw new HttpRequestException("The service is down"));

        (await SearchAsync(db, "refrigerator", service)).Should().Equal("Refrigerator manual");
        (await SearchAsync(db, "cooling", service)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheJob_StoresTheEmbeddingWithItsModel() {
        await using var db = NewSession();
        var id = await WriteAsync(db, "Invoice rules", "Net 30", embed: false);
        (await StoredAsync(db, id)).Should().BeNull();

        await EmbedAsync(db, id, new Embeddings(Meaning));

        (await StoredAsync(db, id)).Should().Be($"{EmbedArticle.Model} [0,1,0]");
        (await EmbedAsync(db, Guid.CreateVersion7(), new Embeddings(Meaning))).IsSuccess.Should().BeTrue("it was deleted");
    }

    // The change enqueued a job of its own, which computes the embedding of the new text.
    [Fact]
    public async Task ATextThatChangedMeanwhile_DoesNotGetTheEmbeddingOfTheOldOne() {
        await using var db = NewSession();
        var id = await WriteAsync(db, "Invoice rules", "Net 30", embed: false);
        var service = new Embeddings(async (text, ct) => {
            await using var other = NewSession();
            await other.ExecuteAsync($"UPDATE articles SET title = 'Refrigerator manual' WHERE id = {id}", ct);
            return Meaning(text);
        });

        await EmbedAsync(db, id, service);
        (await StoredAsync(db, id)).Should().BeNull();

        await EmbedAsync(db, id, new Embeddings(Meaning));
        (await StoredAsync(db, id)).Should().EndWith("[1,0,0.1]");
    }

    // The index the page adds later, with the setting a filtered search needs.
    [Fact]
    public async Task TheIndexOnTheVectors_ChangesNoHits() {
        await using var db = NewSession();
        await WriteAsync(db, "Refrigerator manual", "Read before use");
        await WriteAsync(db, "Invoice rules", "Net 30");
        var before = await SearchAsync(db, "fridge");
        await using var unit = await db.BeginAsync(UnitOfWorkOptions.Default, Ct);

        await db.ExecuteAsync($"CREATE INDEX ix_articles_embedding ON articles USING hnsw (embedding vector_cosine_ops)", Ct);
        await db.ExecuteAsync($"SET LOCAL hnsw.iterative_scan = strict_order", Ct);
        await db.ExecuteAsync($"SET LOCAL enable_seqscan = off", Ct);

        (await SearchAsync(db, "fridge")).Should().Equal(before);
    }

    private sealed class Embeddings(Func<string, CancellationToken, Task<float[]>> answer)
        : IEmbeddingGenerator<string, Embedding<float>> {
        public Embeddings(Func<string, float[]> answer) : this((text, _) => Task.FromResult(answer(text))) {
        }

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) {
            var embeddings = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var value in values) embeddings.Add(new Embedding<float>(await answer(value, cancellationToken)));
            return embeddings;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() {
        }
    }
}
