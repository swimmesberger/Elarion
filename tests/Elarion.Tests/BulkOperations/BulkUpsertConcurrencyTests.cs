using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// Spec 0090, FR-023: two upserts that update the same keys, sent in opposite orders at the same time, do not
/// deadlock each other, because each applies its rows in the order of the match key.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkUpsertConcurrencyTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR023_TwoUpsertsOfTheSameKeysInOppositeOrders_BothSucceed(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Guid.CreateVersion7().ToString("N");
        var keys = Enumerable.Range(0, 100).Select(i => (Id: Guid.CreateVersion7(), Key: $"race-{run}-{i}")).ToList();
        await using var forward = fixture.CreateContext();
        await using var backward = fixture.CreateContext();
        using var forcedForward = BulkMechanisms.Force(forward, mechanism);
        using var forcedBackward = BulkMechanisms.Force(backward, mechanism);
        await forward.Database.OpenConnectionAsync(Ct);
        await backward.Database.OpenConnectionAsync(Ct);

        // The keys are stored first, so every round updates. Two upserts that insert the same new row at the same
        // time are another case: the table has a second unique index (Key) beside the match key, and PostgreSQL
        // answers the race on an index that is not the conflict target with a unique violation, which is the
        // error FR-012 asks for.
        await forward.Counters.ExecuteInsertAsync(
            keys.Select(k => new BulkCounter { Id = k.Id, Key = k.Key, Count = -1 }).ToList(), Ct);

        for (var round = 0; round < 50; round++) {
            var rows = keys.Select(k => new BulkCounter { Id = k.Id, Key = k.Key, Count = round }).ToList();
            List<BulkCounter> reversed = [.. Enumerable.Reverse(rows)];

            var results = await Task.WhenAll(
                Task.Run(() => forward.Counters.ExecuteUpsertAsync(rows, Ct), Ct),
                Task.Run(() => backward.Counters.ExecuteUpsertAsync(reversed, Ct), Ct));

            results.Should().Equal(100L, 100L);
        }

        await using var verify = fixture.CreateContext();
        var ids = keys.Select(k => k.Id).ToList();
        (await verify.Counters.Where(c => ids.Contains(c.Id)).Select(c => c.Count).Distinct().ToListAsync(Ct))
            .Should().Equal(49);
    }
}
