using Elarion.Abstractions.Serialization;
using Elarion.Actors.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Actors;

/// <summary>
/// A PostgreSQL store host per <see cref="StoreHost"/> whose migration plan created the actor snapshot table, with the
/// test state types in the canonical JSON options. Skips (never fails) when Docker is unavailable.
/// </summary>
public sealed class PostgreSqlActorSnapshotStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlActorSnapshots();
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(ActorStateTestContext.Default));
    }
}
