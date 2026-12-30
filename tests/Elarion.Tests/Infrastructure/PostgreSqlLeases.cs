using System.Diagnostics;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>The lease of a worker on PostgreSQL, where another node may take its runs over the moment the lease ends.</summary>
public static class PostgreSqlLeases {
    /// <summary>
    /// Keeps <paramref name="worker"/>, a row of the table <paramref name="workers"/>, from renewing its lease, and checks that
    /// its run is asked to stop while the lease still lasts. <paramref name="stopped"/> is the <see cref="Stopwatch"/>
    /// timestamp at which the run was.
    /// </summary>
    public static async Task AssertRunStopsWithinTheLeaseAsync(StoreTestScope scope, SqlStatement workers, Guid worker, Task<long> stopped, CancellationToken ct) {
        await using var tx = await scope.Get<ISqlDatabase>().BeginTransactionAsync(ct);
        await tx.ExecuteAsync($"SELECT 1 FROM {workers} WHERE id = {worker} FOR UPDATE", ct);
        // The database says how long the lease still lasts, as its clock need not be the one of this process.
        var asked = Stopwatch.GetTimestamp();
        var left = TimeSpan.FromSeconds(await tx.QueryValueAsync<double>(
            $"SELECT extract(epoch FROM lease_until - clock_timestamp())::float8 FROM {workers} WHERE id = {worker}", ct));

        var after = Stopwatch.GetElapsedTime(asked, await stopped.WaitAsync(Wait.Default, ct));
        Assert.True(after < left, $"The run was asked to stop after {after}, and the lease lasted for {left}.");
    }
}
