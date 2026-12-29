using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>How many rows of a table the statements of an open transaction read, the ones the filter dropped among them.</summary>
/// <remarks>
/// A plan that takes the wrong index answers the same rows, so only this shows it. The counters are the transaction's own: what
/// others do meanwhile is not in them.
/// </remarks>
internal static class RowsRead {
    public static async Task<long> OfAsync(ISqlSession session, string table, Func<Task> work) {
        Assert.NotNull(session.CurrentTransaction);
        var before = await SoFarAsync(session, table);
        await work();
        return await SoFarAsync(session, table) - before;
    }

    /// <summary>Fails when somebody counted the rows of the table: with statistics the plans under test are others.</summary>
    public static async Task AssertNoStatisticsAsync(ISqlSession session, string table) {
        Assert.Equal(-1f, await session.QueryValueAsync<float>(
            $"SELECT reltuples FROM pg_class WHERE oid = to_regclass({table})", TestContext.Current.CancellationToken));
    }

    private static Task<long> SoFarAsync(ISqlSession session, string table) {
        return session.QueryValueAsync<long>(
            $"SELECT seq_tup_read + coalesce(idx_tup_fetch, 0) FROM pg_stat_xact_user_tables WHERE relid = to_regclass({table})",
            TestContext.Current.CancellationToken);
    }
}
