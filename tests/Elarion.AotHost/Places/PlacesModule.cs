using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Paging;
using Elarion.Migrations;
using Elarion.Sql;

[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.AotHost.Places;

/// <summary>
/// A search field and a vector column in a native binary (spec 0166, FR-025): a record is written with its embedding, found by a
/// part of its name, by a similar word, and by its neighbours. The database needs pgvector.
/// </summary>
[AppModule("Places")]
public static partial class PlacesModule {
    /// <summary>The function of the search column, and the module's table.</summary>
    public static void AddPlaces(IServiceCollection services) {
        services.AddElarionPostgreSqlSearch();
        services.AddCodeMigration<CreatePlaces>();
    }
}

/// <summary>A place, with an embedding of three numbers.</summary>
[SqlRecord("places")]
public sealed partial record Place {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    [SqlColumn(TypeName = "vector")] public required float[] Embedding { get; init; }
}

/// <summary>Creates the types, the table, its search column and the index on it in one run.</summary>
public sealed class CreatePlaces : ICodeMigration {
    public string Version => "20261229120000";

    public string Description => "Create the places";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("""
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TABLE places (
                id uuid PRIMARY KEY,
                name text NOT NULL,
                embedding vector(3) NOT NULL,
                search text NOT NULL GENERATED ALWAYS AS (elarion_search_text(name)) STORED);
            CREATE INDEX ix_places_search ON places USING gin (search gin_trgm_ops);
            """, cancellationToken);
    }
}

/// <summary>Writes a place through the generated statements.</summary>
[Operation("places.add")]
[HttpEndpoint("places")]
public sealed class AddPlace(ISqlSession db) : IHandler<AddPlace.Command> {
    public sealed record Command(string Name, float[] Embedding) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await db.InsertAsync(new Place { Id = Guid.CreateVersion7(), Name = command.Name, Embedding = command.Embedding }, ct);
        return Result.Success();
    }
}

/// <summary>A hit of the search.</summary>
[SqlRecord]
public sealed partial record PlaceHit {
    public required string Name { get; init; }

    public required int Position { get; init; }
}

/// <summary>Finds places by parts of their names, or by similar words.</summary>
[Operation("places.search")]
[HttpEndpoint("places/search")]
public sealed class SearchPlaces(ISqlSession db) : IHandler<SearchPlaces.Query, Result<SearchPage<PlaceHit>>> {
    public sealed record Query : IQuery, IOffsetPageRequest {
        public string? Search { get; init; }

        public int Page { get; init; } = 1;

        public int Size { get; init; } = 20;

        public string? Sort { get; init; }
    }

    private static readonly SqlSortMap<PlaceHit> Sort = SqlSortMap<PlaceHit>
        .CreateBuilder("relevance", PlaceHit.SortBy.Position).ThenBy(PlaceHit.SortBy.Name)
        .Build();

    public async ValueTask<Result<SearchPage<PlaceHit>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } badSort) return badSort;

        return await db.SearchPageAsync<PlaceHit>(query.Search, $"search",
            s => $"SELECT name, {s.Position} AS position FROM places WHERE {s.Matches}",
            query, Sort, new SqlSearchOptions { SimilarWords = true }, ct);
    }
}

/// <summary>The places in the order of their distance from an embedding, read with theirs.</summary>
[Operation("places.near")]
[HttpEndpoint(HttpVerb.Post, "places/near")]
public sealed class NearPlaces(ISqlSession db) : IHandler<NearPlaces.Query, Result<IReadOnlyList<NearPlaces.Neighbour>>> {
    public sealed record Query(float[] Embedding) : IQuery;

    public sealed record Neighbour(string Name, float[] Embedding);

    public async ValueTask<Result<IReadOnlyList<Neighbour>>> HandleAsync(Query query, CancellationToken ct) {
        var places = await db.QueryAsync<Place>(
            $"{Place.Select} ORDER BY embedding <=> {SqlArray.Of(query.Embedding)}::vector LIMIT 10", ct);
        return Result<IReadOnlyList<Neighbour>>.Success([.. places.Select(static place => new Neighbour(place.Name, place.Embedding))]);
    }
}
