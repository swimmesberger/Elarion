using Elarion.Abstractions;
using Elarion.Sql;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Shipping;

/// <summary>
/// A stream handler of the Shipping module of the module boundary tests (ADR-0172): startup and every step of its
/// sequence read the role its statements run as from the scope's SQL session.
/// </summary>
internal sealed class ShippingParcelStream(ISqlSession session) : IStreamHandler<int, string> {
    public async ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(int request, CancellationToken ct) {
        var startup = await CurrentUserAsync(ct);
        return Result<IAsyncEnumerable<string>>.Success(Read(startup, request, ct));
    }

    private async IAsyncEnumerable<string> Read(string startup, int steps,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default) {
        yield return startup;
        for (var step = 0; step < steps; step++) yield return await CurrentUserAsync(ct);
    }

    private async Task<string> CurrentUserAsync(CancellationToken ct) {
        var connection = await session.GetConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = session.CurrentTransaction;
        command.CommandText = "SELECT current_user::text";
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }
}
