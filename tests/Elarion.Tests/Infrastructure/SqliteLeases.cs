using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>The lease of a worker on SQLite, where a renewal waits for the one writer of the file.</summary>
public static class SqliteLeases {
    /// <summary>
    /// Keeps the file busy for longer than the lease of the host's one worker, and checks that the renewal which waited
    /// meanwhile lasts a whole lease from the end of that transaction, not from when it was asked for.
    /// <paramref name="leaseUntil"/> reads the end of the lease.
    /// </summary>
    public static async Task AssertRenewalLastsAsync(StoreHostView host, SqlStatement leaseUntil, TimeSpan lease, CancellationToken ct) {
        await Wait.UntilAsync(async () => await LeaseAsync() is not null);
        DateTimeOffset before, released;
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
            await scope.WriteBusinessRowAsync("writer", ct);
            before = await scope.Session.QueryValueAsync<DateTimeOffset>(leaseUntil, ct);
            await Task.Delay(lease * 1.5, ct);
            released = DateTimeOffset.UtcNow;
            await unit.CommitAsync(ct);
        }

        var renewed = before;
        while (renewed == before) {
            await Task.Delay(5, ct);
            renewed = (await LeaseAsync())!.Value;
        }

        // The database keeps the time a little less exactly than the clock tells it.
        Assert.True(renewed >= released + lease - TimeSpan.FromMilliseconds(1),
            $"The first renewal after the writer ended at {released:O} lasts until {renewed:O}, less than the lease of {lease}.");
        return;

        async Task<DateTimeOffset?> LeaseAsync() {
            await using var scope = host.CreateScope();
            return await scope.Session.QueryValueOrDefaultAsync<DateTimeOffset?>(leaseUntil, ct);
        }
    }
}
