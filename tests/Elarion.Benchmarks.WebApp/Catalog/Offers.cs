using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Validation;
using Elarion.Sql;

namespace Elarion.Benchmarks.WebApp.Catalog;

/// <summary>An offer as the operations answer it.</summary>
public sealed record Offer(long Id, string Name, decimal Price, int Stock, int Version);

/// <summary>
/// A row of the <c>offers</c> table: read by every visitor and rarely changed, so its query is cached. The columns are those of a
/// product, so that <c>offers.update</c> does what <c>products.update</c> does and evicts besides (spec 0150, SC-006).
/// </summary>
[SqlRecord("offers")]
internal sealed partial record OfferRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Name { get; init; }

    public required decimal Price { get; init; }

    public required int Stock { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    [SqlVersion] public int Version { get; init; }

    public Offer ToOffer() => new(Id, Name, Price, Stock, Version);
}

[Operation("offers.create")]
internal sealed class CreateOffer(ISqlSession db, TimeProvider clock) : IHandler<CreateOffer.Command, Result<Offer>> {
    public sealed record Command : ICommand {
        [Required] [StringLength(200)] public required string Name { get; init; }

        [DecimalRange(typeof(ProductPrice), nameof(ProductPrice.Min), nameof(ProductPrice.Max))]
        public required decimal Price { get; init; }

        [Range(0, 1_000_000)] public required int Stock { get; init; }
    }

    public async ValueTask<Result<Offer>> HandleAsync(Command command, CancellationToken ct) {
        var row = await db.InsertAsync(new OfferRow {
            Name = command.Name,
            Price = command.Price,
            Stock = command.Stock,
            CreatedAt = clock.GetUtcNow(),
        }, ct);
        return row.ToOffer();
    }
}

[Operation("offers.get")]
[Cacheable(DurationSeconds = 600, Scope = HandlerCacheScope.Global)]
internal sealed class GetOffer(ISqlSession db) : IHandler<GetOffer.Query, Result<Offer>> {
    public sealed record Query : IQuery {
        public required long Id { get; init; }
    }

    public async ValueTask<Result<Offer>> HandleAsync(Query query, CancellationToken ct) {
        var row = await db.FindAsync(OfferRow.ByKey(query.Id), ct);
        return row is null ? AppError.NotFound($"Offer {query.Id} was not found.") : row.ToOffer();
    }
}

/// <summary>Evicts what <see cref="GetOffer"/> answered, with its commit and without saying so.</summary>
[Operation("offers.update")]
internal sealed class UpdateOffer(ISqlSession db) : IHandler<UpdateOffer.Command, Result<Offer>> {
    public sealed record Command : ICommand {
        public required long Id { get; init; }

        public required int Version { get; init; }

        [Required] [StringLength(200)] public required string Name { get; init; }

        [DecimalRange(typeof(ProductPrice), nameof(ProductPrice.Min), nameof(ProductPrice.Max))]
        public required decimal Price { get; init; }

        [Range(0, 1_000_000)] public required int Stock { get; init; }
    }

    public async ValueTask<Result<Offer>> HandleAsync(Command command, CancellationToken ct) {
        var found = await db.FindAsync(OfferRow.ByKey(command.Id), command.Version, ct);
        if (!found.IsSuccess) return found.Error;

        var saved = await db.UpdateAsync(
            found.Value with { Name = command.Name, Price = command.Price, Stock = command.Stock }, ct);
        return saved.IsSuccess ? saved.Value.ToOffer() : saved.Error;
    }
}
