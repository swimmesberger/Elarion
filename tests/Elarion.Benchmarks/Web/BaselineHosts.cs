using Elarion.Benchmarks.WebApp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Benchmarks.Web;

/// <summary>
/// The two baseline hosts of the end-to-end web benchmark. They share <see cref="BenchmarkInfrastructure"/> with the
/// Elarion host and answer the same URLs with the same JSON, so a difference between the arms is the application layer.
/// The lambdas are hand-written in this compilation, where the Request Delegate Generator compiles them
/// (EnableRequestDelegateGenerator in the project file).
/// </summary>
internal static class BaselineHosts {
    public static WebApplication Build(WebArm arm, BenchmarkHostOptions options) => arm switch {
        WebArm.AspNetCore => BuildAspNetCore(options),
        WebArm.HandWritten => BuildHandWritten(options),
        WebArm.Elarion => CatalogHost.Build(options),
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, null),
    };

    private static WebApplication CreateBuilderAndApp(BenchmarkHostOptions options, Action<IServiceCollection>? services) {
        var builder = WebApplication.CreateBuilder(options.Args);
        BenchmarkInfrastructure.ConfigureShared(builder, options);
        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.TypeInfoResolverChain.Insert(0, WebBenchJsonContext.Default));
        services?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }

    // ASP.NET Core with nothing behind it: each operation reads its request and answers a response of the same shape
    // and size as the real one.
    private static WebApplication BuildAspNetCore(BenchmarkHostOptions options) {
        var app = CreateBuilderAndApp(options, null);
        var rpc = app.MapGroup("/rpc").RequireAuthorization(policy => policy.RequireRole(BenchmarkInfrastructure.Role));
        var stored = new ProductDto(1, "Desk lamp", 19.90m, 5, 1);
        var page = new ProductPageDto(
            Enumerable.Range(1, 20).Select(static i => new ProductDto(i, "Product " + i, 9.90m + i, i, 1)).ToArray(),
            1000, true, false);

        rpc.MapPost("/products.create", (CreateRequest request) => TypedResults.Ok(
            new ProductDto(stored.Id, request.Name, request.Price, request.Stock, 1)));
        rpc.MapPost("/products.get", (IdRequest request) => TypedResults.Ok(stored with { Id = request.Id }));
        rpc.MapPost("/products.update", (UpdateRequest request) => TypedResults.Ok(
            new ProductDto(request.Id, request.Name, request.Price, request.Stock, request.Version + 1)));
        rpc.MapPost("/products.delete", (IdRequest request) => TypedResults.NoContent());
        rpc.MapPost("/products.list", (ListRequest request) => TypedResults.Ok(page));
        rpc.MapPost("/offers.create", (CreateRequest request) => TypedResults.Ok(
            new ProductDto(stored.Id, request.Name, request.Price, request.Stock, 1)));
        rpc.MapPost("/offers.get", (IdRequest request) => TypedResults.Ok(stored with { Id = request.Id }));
        rpc.MapPost("/offers.update", (UpdateRequest request) => TypedResults.Ok(
            new ProductDto(request.Id, request.Name, request.Price, request.Stock, request.Version + 1)));
        return app;
    }

    // The operations written by hand for speed on the same database: one connection per request from the provider's
    // pool, a write transaction around every write, the fewest statements each operation needs.
    private static WebApplication BuildHandWritten(BenchmarkHostOptions options) {
        var database = new InMemorySqliteDatabase();
        var app = CreateBuilderAndApp(options, services => {
            services.AddSingleton(database);
            services.AddMemoryCache();
        });
        using (var connection = new SqliteConnection(database.ConnectionString)) {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE products (
                    id INTEGER PRIMARY KEY, name TEXT NOT NULL, price TEXT NOT NULL, stock INTEGER NOT NULL,
                    created_at TEXT NOT NULL, version INTEGER NOT NULL);
                CREATE INDEX ix_products_name ON products (name, id);
                CREATE TABLE offers (
                    id INTEGER PRIMARY KEY, name TEXT NOT NULL, price TEXT NOT NULL, stock INTEGER NOT NULL,
                    created_at TEXT NOT NULL, version INTEGER NOT NULL);
                CREATE INDEX ix_offers_name ON offers (name, id);
                """;
            command.ExecuteNonQuery();
        }

        var rpc = app.MapGroup("/rpc").RequireAuthorization(policy => policy.RequireRole(BenchmarkInfrastructure.Role));

        rpc.MapPost("/products.create", static (CreateRequest request, [FromServices] InMemorySqliteDatabase db,
            CancellationToken ct) => CreateAsync(Products, request, db, ct));

        rpc.MapPost("/products.get", static async Task<IResult> (IdRequest request,
            [FromServices] InMemorySqliteDatabase db, CancellationToken ct) => {
            await using var connection = await OpenAsync(db, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, name, price, stock, version FROM products WHERE id = $id";
            command.Parameters.AddWithValue("$id", request.Id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? TypedResults.Ok(ReadProduct(reader)) : TypedResults.NotFound();
        });

        rpc.MapPost("/products.update", static (UpdateRequest request, [FromServices] InMemorySqliteDatabase db,
            CancellationToken ct) => UpdateAsync(Products, request, db, null, ct));

        rpc.MapPost("/products.delete", static async Task<IResult> (IdRequest request,
            [FromServices] InMemorySqliteDatabase db, CancellationToken ct) => {
            await using var connection = await OpenAsync(db, ct);
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM products WHERE id = $id";
            command.Parameters.AddWithValue("$id", request.Id);
            var deleted = await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
        });

        rpc.MapPost("/products.list", static async Task<IResult> (ListRequest request,
            [FromServices] InMemorySqliteDatabase db, CancellationToken ct) => {
            if (request.Sort is not (null or "id")) return TypedResults.Problem(statusCode: 400, title: "Unknown sort key.");
            var size = Math.Clamp(request.Size, 1, 100);
            var page = Math.Max(request.Page, 1);

            await using var connection = await OpenAsync(db, ct);
            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT count(*) FROM products";
            var total = (int)(long)(await count.ExecuteScalarAsync(ct))!;

            var items = new List<ProductDto>(size);
            if (total > 0) {
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT id, name, price, stock, version FROM products ORDER BY id LIMIT $limit OFFSET $offset";
                command.Parameters.AddWithValue("$limit", size);
                command.Parameters.AddWithValue("$offset", (page - 1) * size);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) items.Add(ReadProduct(reader));
            }

            return TypedResults.Ok(new ProductPageDto(items, total, page * size < total, page > 1));
        });

        rpc.MapPost("/offers.create", static (CreateRequest request, [FromServices] InMemorySqliteDatabase db,
            CancellationToken ct) => CreateAsync(Offers, request, db, ct));

        rpc.MapPost("/offers.update", static (UpdateRequest request, [FromServices] InMemorySqliteDatabase db,
            [FromServices] IMemoryCache cache, CancellationToken ct) => UpdateAsync(Offers, request, db, cache, ct));

        // The cache of the platform, removed after the commit. Unlike the framework's it can keep an answer that was read
        // before that commit and stored after the removal; the benchmark never has the two at once for one offer.
        rpc.MapPost("/offers.get", static async Task<IResult> (IdRequest request,
            [FromServices] InMemorySqliteDatabase db, [FromServices] IMemoryCache cache, CancellationToken ct) => {
            if (cache.TryGetValue(request.Id, out ProductDto? kept)) return TypedResults.Ok(kept);

            await using var connection = await OpenAsync(db, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, name, price, stock, version FROM offers WHERE id = $id";
            command.Parameters.AddWithValue("$id", request.Id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return TypedResults.NotFound();

            return TypedResults.Ok(cache.Set(request.Id, ReadProduct(reader), TimeSpan.FromMinutes(10)));
        });
        return app;
    }

    // The statements of the two tables of one shape, written out so that no call builds them.
    private sealed record Statements(string Insert, string Update, string Exists);

    private static readonly Statements Products = new(
        "INSERT INTO products (name, price, stock, created_at, version) VALUES ($name, $price, $stock, $at, 0) RETURNING id",
        """
        UPDATE products SET name = $name, price = $price, stock = $stock, version = version + 1
        WHERE id = $id AND version = $version
        RETURNING id, name, price, stock, version
        """,
        "SELECT 1 FROM products WHERE id = $id");

    private static readonly Statements Offers = new(
        "INSERT INTO offers (name, price, stock, created_at, version) VALUES ($name, $price, $stock, $at, 0) RETURNING id",
        """
        UPDATE offers SET name = $name, price = $price, stock = $stock, version = version + 1
        WHERE id = $id AND version = $version
        RETURNING id, name, price, stock, version
        """,
        "SELECT 1 FROM offers WHERE id = $id");

    private static async Task<IResult> CreateAsync(
        Statements statements, CreateRequest request, InMemorySqliteDatabase db, CancellationToken ct) {
        if (Invalid(request.Name, request.Price, request.Stock) is { } problem) return problem;

        await using var connection = await OpenAsync(db, ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = statements.Insert;
        command.Parameters.AddWithValue("$name", request.Name);
        command.Parameters.AddWithValue("$price", request.Price);
        command.Parameters.AddWithValue("$stock", request.Stock);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow);
        var id = (long)(await command.ExecuteScalarAsync(ct))!;
        await transaction.CommitAsync(ct);
        return TypedResults.Ok(new ProductDto(id, request.Name, request.Price, request.Stock, 0));
    }

    private static async Task<IResult> UpdateAsync(
        Statements statements, UpdateRequest request, InMemorySqliteDatabase db, IMemoryCache? cache, CancellationToken ct) {
        if (Invalid(request.Name, request.Price, request.Stock) is { } problem) return problem;

        await using var connection = await OpenAsync(db, ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = statements.Update;
        command.Parameters.AddWithValue("$id", request.Id);
        command.Parameters.AddWithValue("$version", request.Version);
        command.Parameters.AddWithValue("$name", request.Name);
        command.Parameters.AddWithValue("$price", request.Price);
        command.Parameters.AddWithValue("$stock", request.Stock);
        ProductDto? saved = null;
        await using (var reader = await command.ExecuteReaderAsync(ct)) {
            if (await reader.ReadAsync(ct)) saved = ReadProduct(reader);
        }

        if (saved is null) {
            // As the SQL tier does on the failure path only: tell a lost update from a missing row.
            await using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = statements.Exists;
            exists.Parameters.AddWithValue("$id", request.Id);
            return await exists.ExecuteScalarAsync(ct) is null ? TypedResults.NotFound() : TypedResults.Conflict();
        }

        await transaction.CommitAsync(ct);
        cache?.Remove(request.Id);
        return TypedResults.Ok(saved);
    }

    private static async Task<SqliteConnection> OpenAsync(InMemorySqliteDatabase db, CancellationToken ct) {
        var connection = new SqliteConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static ProductDto ReadProduct(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetDecimal(2), reader.GetInt32(3), reader.GetInt32(4));

    private static IResult? Invalid(string? name, decimal price, int stock) {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
            return TypedResults.Problem(statusCode: 400, title: "The name is required and at most 200 characters.");
        if (price is < 0m or > 1_000_000m)
            return TypedResults.Problem(statusCode: 400, title: "The price is out of range.");
        if (stock is < 0 or > 1_000_000)
            return TypedResults.Problem(statusCode: 400, title: "The stock is out of range.");
        return null;
    }
}
