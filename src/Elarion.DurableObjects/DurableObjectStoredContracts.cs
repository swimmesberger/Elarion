using System.Runtime.CompilerServices;
using System.Text.Json;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.DurableObjects;

/// <summary>The states of the composed durable objects.</summary>
internal sealed class DurableObjectStoredContracts(DurableObjectCatalog catalog) : IStoredContracts {
    private const int PageSize = 200;

    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.All.Select(static durable => new StoredContract {
            Kind = StoredContractKinds.Objects, Name = durable.Name, Module = durable.Module, PayloadType = durable.StateType
        })
    ];

    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        // Where each tenant has a store, an object belongs to a tenant.
        if (TenantLabel.Read(services) is null && services.GetService(typeof(IStoreLoop)) is not null) yield break;

        var session = services.GetRequiredService<ISqlSession>();
        var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
        var types = catalog.All.ToDictionary(static durable => durable.Name, static durable => durable.StateType, StringComparer.Ordinal);
        StoredObject? last = null;
        while (true) {
            var after = last is null
                ? SqlStatement.Empty
                : new SqlStatement($" WHERE (tenant_id, name, key) > ({last.TenantId}, {last.Name}, {last.Key})");
            var page = await session.QueryAsync<StoredObject>(
                    $"""
                     SELECT tenant_id, name, key, state::text AS state FROM elarion_durable_objects{after}
                     ORDER BY tenant_id, name, key LIMIT {PageSize}
                     """, cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in page) {
                var rows = new StoredContractRows { Kind = StoredContractKinds.Objects, Name = row.Name };
                yield return rows with { Open = 1 };
                if (row.State is not null && types.TryGetValue(row.Name, out var type) && ErrorOf(row.State, type, json) is { } error)
                    yield return rows with { Error = error, Row = row.TenantId.Length == 0 ? row.Key : $"{row.Key} (tenant {row.TenantId})" };
            }

            if (page.Count < PageSize) yield break;

            last = page[^1];
        }
    }

    private static Exception? ErrorOf(string state, Type type, JsonSerializerOptions json) {
        try {
            JsonSerializer.Deserialize(state, json.GetTypeInfo(type));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) {
            return ex;
        }
    }
}

/// <summary>A stored object, as the check of what is stored reads it.</summary>
[SqlRecord]
internal sealed partial record StoredObject {
    public required string TenantId { get; init; }
    public required string Name { get; init; }
    public required string Key { get; init; }
    public string? State { get; init; }
}
