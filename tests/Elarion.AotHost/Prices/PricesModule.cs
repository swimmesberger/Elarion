using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Modules;
using Elarion.Migrations;
using Elarion.Sql;

namespace Elarion.AotHost.Prices;

/// <summary>
/// A cached query in a native binary (spec 0150): the generated metadata writes the result to bytes and reads it back, and the command
/// that changes it evicts it with its commit, on every node.
/// </summary>
[AppModule("Prices")]
public static partial class PricesModule {
    public static void AddPrices(IServiceCollection services) {
        services.AddCodeMigration<CreatePrices>();
    }
}

/// <summary>The price of an item.</summary>
[SqlRecord("prices")]
public sealed partial record PriceRow {
    [SqlKey] public required string Item { get; init; }

    public required int Cents { get; init; }
}

/// <summary>Creates the table of <see cref="PriceRow"/>.</summary>
public sealed class CreatePrices : ICodeMigration {
    public string Version => "20261228120000";

    public string Description => "Create the prices";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("CREATE TABLE prices (item text PRIMARY KEY, cents integer NOT NULL)", cancellationToken);
    }
}

/// <summary>A price, and which run of the handler read it: two answers with the same one came from the cache.</summary>
public sealed record Price(int Cents, Guid Reading);

/// <summary>Reads a price, once until it changes.</summary>
[Operation("prices.get")]
[HttpEndpoint("prices/{item}")]
[Cacheable(DurationSeconds = 600, Scope = HandlerCacheScope.Global)]
public sealed class GetPrice(ISqlSession db) : IHandler<GetPrice.Query, Result<Price>> {
    public sealed record Query(string Item) : IQuery;

    public async ValueTask<Result<Price>> HandleAsync(Query query, CancellationToken ct) {
        var row = await db.FindAsync(PriceRow.ByKey(query.Item), ct);
        return row is null ? AppError.NotFound("Nobody has set this price.") : new Price(row.Cents, Guid.CreateVersion7());
    }
}

/// <summary>Sets a price.</summary>
[Operation("prices.set")]
[HttpEndpoint("prices")]
public sealed class SetPrice(ISqlSession db) : IHandler<SetPrice.Command> {
    public sealed record Command(string Item, int Cents) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await db.UpsertAsync(new PriceRow { Item = command.Item, Cents = command.Cents }, ct);
        return Result.Success();
    }
}
