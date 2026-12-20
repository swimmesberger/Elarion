using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Validation;
using Elarion.Paging;
using Elarion.Sql;

namespace Elarion.Benchmarks.WebApp.Catalog;

/// <summary>
/// The catalog: products, created, read, changed, deleted and listed the way an application on the SQL tier writes them.
/// Every handler requires its operation's permission (ADR-0141), every command runs in the session's transaction, and
/// every request DTO is validated with DataAnnotations before its handler runs.
/// </summary>
[AppModule("Catalog")]
public static partial class CatalogModule;

/// <summary>A product as the operations answer it; <see cref="Version"/> comes back with an update or a delete.</summary>
public sealed record Product(long Id, string Name, decimal Price, int Stock, int Version);

/// <summary>The bounds of a product's price.</summary>
public static class ProductPrice {
    public const decimal Min = 0m;
    public const decimal Max = 1_000_000m;
}

/// <summary>A row of the <c>products</c> table.</summary>
[SqlRecord("products")]
internal sealed partial record ProductRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Name { get; init; }

    public required decimal Price { get; init; }

    public required int Stock { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    [SqlVersion] public int Version { get; init; }

    public Product ToProduct() => new(Id, Name, Price, Stock, Version);
}

[Operation("products.create")]
internal sealed class CreateProduct(ISqlSession db, TimeProvider clock) : IHandler<CreateProduct.Command, Result<Product>> {
    public sealed record Command : ICommand {
        [Required] [StringLength(200)] public required string Name { get; init; }

        [DecimalRange(typeof(ProductPrice), nameof(ProductPrice.Min), nameof(ProductPrice.Max))]
        public required decimal Price { get; init; }

        [Range(0, 1_000_000)] public required int Stock { get; init; }
    }

    public async ValueTask<Result<Product>> HandleAsync(Command command, CancellationToken ct) {
        var row = await db.InsertAsync(new ProductRow {
            Name = command.Name,
            Price = command.Price,
            Stock = command.Stock,
            CreatedAt = clock.GetUtcNow(),
        }, ct);
        return row.ToProduct();
    }
}

[Operation("products.get")]
internal sealed class GetProduct(ISqlSession db) : IHandler<GetProduct.Query, Result<Product>> {
    public sealed record Query : IQuery {
        public required long Id { get; init; }
    }

    public async ValueTask<Result<Product>> HandleAsync(Query query, CancellationToken ct) {
        var row = await db.FindAsync(ProductRow.ByKey(query.Id), ct);
        return row is null ? AppError.NotFound($"Product {query.Id} was not found.") : row.ToProduct();
    }
}

[Operation("products.update")]
internal sealed class UpdateProduct(ISqlSession db) : IHandler<UpdateProduct.Command, Result<Product>> {
    public sealed record Command : ICommand {
        public required long Id { get; init; }

        public required int Version { get; init; }

        [Required] [StringLength(200)] public required string Name { get; init; }

        [DecimalRange(typeof(ProductPrice), nameof(ProductPrice.Min), nameof(ProductPrice.Max))]
        public required decimal Price { get; init; }

        [Range(0, 1_000_000)] public required int Stock { get; init; }
    }

    public async ValueTask<Result<Product>> HandleAsync(Command command, CancellationToken ct) {
        var found = await db.FindAsync(ProductRow.ByKey(command.Id), command.Version, ct);
        if (!found.IsSuccess) return found.Error;

        var saved = await db.UpdateAsync(
            found.Value with { Name = command.Name, Price = command.Price, Stock = command.Stock }, ct);
        return saved.IsSuccess ? saved.Value.ToProduct() : saved.Error;
    }
}

[Operation("products.delete")]
internal sealed class DeleteProduct(ISqlSession db) : IHandler<DeleteProduct.Command, Result<Unit>> {
    public sealed record Command : ICommand {
        public required long Id { get; init; }
    }

    public async ValueTask<Result<Unit>> HandleAsync(Command command, CancellationToken ct) {
        return await db.DeleteAsync(ProductRow.ByKey(command.Id), ct)
            ? Unit.Value
            : AppError.NotFound($"Product {command.Id} was not found.");
    }
}

[Operation("products.list")]
[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]
internal sealed class ListProducts(ISqlSession db) : IHandler<ListProducts.Query, Result<OffsetPage<Product>>> {
    public sealed record Query : IQuery, IOffsetPageRequest {
        [Range(1, int.MaxValue)] public int Page { get; init; } = 1;

        [Range(1, 100)] public int Size { get; init; } = 20;

        public string? Sort { get; init; }
    }

    private static readonly SqlSortMap<ProductRow> Sort = SqlSortMap<ProductRow>
        .CreateBuilder("id", ProductRow.SortBy.Id)
        .Add("name", ProductRow.SortBy.Name).ThenBy(ProductRow.SortBy.Id)
        .Build();

    public async ValueTask<Result<OffsetPage<Product>>> HandleAsync(Query query, CancellationToken ct) {
        if (Sort.Validate(query.Sort) is { } badSort) return badSort;

        var page = await db.QueryOffsetPageAsync<ProductRow>($"{ProductRow.Select}", query, Sort, maxSize: 100, ct);
        return page.Map(static row => row.ToProduct());
    }
}
