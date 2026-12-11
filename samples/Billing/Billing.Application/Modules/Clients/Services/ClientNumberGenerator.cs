using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Sql;

namespace Billing.Application.Modules.Clients.Services;

public interface IClientNumberGenerator {
    ValueTask<string> NextAsync(string ownerId, CancellationToken ct);
}

[Service(typeof(IClientNumberGenerator))]
public sealed class ClientNumberGenerator(ISqlSession db) : IClientNumberGenerator {
    public async ValueTask<string> NextAsync(string ownerId, CancellationToken ct) {
        var count = await db.ExecuteScalarAsync<long>(
            $"SELECT count(*) FROM {Client.Table} WHERE owner_id = {ownerId}", ct);
        return $"C-{count + 1:D6}";
    }
}
