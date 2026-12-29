using System.Data;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.BulkOperations;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// The choice of mechanism (spec 0090, plan "How a call is sent") as a pure function, which column shapes travel as
/// arrays, and FR-029: an insert or an upsert of a list of 1,000 entities is one statement and creates no database
/// object.
/// </summary>
public sealed class BulkMechanismTests {
    // The thresholds come from the benchmark (ADR-0249, "Benchmarks"): a plain insert takes the arrays up to 2,000 rows,
    // an upsert up to 4,000.
    [Theory]
    [InlineData("Insert", false, 10, true, "Arrays")]
    [InlineData("Insert", false, 2_000, true, "Arrays")]
    [InlineData("Insert", false, 2_001, true, "Direct")]
    [InlineData("Insert", false, null, true, "Direct")]
    [InlineData("Insert", false, 10, false, "Direct")]
    [InlineData("Insert", false, 100_000, false, "Direct")]
    [InlineData("Insert", true, 10, true, "Arrays")]
    [InlineData("Insert", true, 2_000, true, "Arrays")]
    [InlineData("Insert", true, 2_001, true, "Staged")]
    [InlineData("Insert", true, null, true, "Staged")]
    [InlineData("Insert", true, 10, false, "Staged")]
    [InlineData("Upsert", false, 1, true, "Arrays")]
    [InlineData("Upsert", false, 2_001, true, "Arrays")]
    [InlineData("Upsert", false, 4_000, true, "Arrays")]
    [InlineData("Upsert", true, 4_000, true, "Arrays")]
    [InlineData("Upsert", false, 4_001, true, "Staged")]
    [InlineData("Upsert", false, null, true, "Staged")]
    [InlineData("Upsert", false, 10, false, "Staged")]
    public void Choose_IsAFunctionOfVerbRowSecurityCountAndColumns(
        string verb,
        bool rowSecurityApplies,
        int? count,
        bool arraysCarryColumns,
        string expected) {
        BulkWriteExecutor.Choose(Enum.Parse<BulkWriteVerb>(verb), readBack: false, rowSecurityApplies, count,
                arraysCarryColumns)
            .Should().Be(Enum.Parse<BulkWriteMechanism>(expected));
    }

    // Spec 0090, FR-024, FR-029: a read-back needs RETURNING, which a COPY into the table cannot give, so it takes the
    // arrays where they can carry the call and is staged otherwise; it never copies into the table, so it never asks
    // whether row-level security applies.
    // Its alternative is staging, as an upsert's is, so it takes the arrays up to the upsert's threshold.
    [Theory]
    [InlineData("Insert", 10, true, "Arrays")]
    [InlineData("Insert", 2_001, true, "Arrays")]
    [InlineData("Insert", 4_000, true, "Arrays")]
    [InlineData("Insert", 4_001, true, "Staged")]
    [InlineData("Insert", 10, false, "Staged")]
    [InlineData("Upsert", 4_000, true, "Arrays")]
    [InlineData("Upsert", 4_001, true, "Staged")]
    [InlineData("Upsert", 10, false, "Staged")]
    public void Spec0090_FR024_AReadBack_TakesTheArraysOrIsStaged_NeverTheDirectCopy(
        string verb,
        int count,
        bool arraysCarryColumns,
        string expected) {
        var parsed = Enum.Parse<BulkWriteVerb>(verb);
        BulkWriteExecutor.AsksRowSecurity(parsed, readBack: true, count, arraysCarryColumns).Should().BeFalse();
        foreach (var rowSecurityApplies in new[] { false, true })
            BulkWriteExecutor.Choose(parsed, readBack: true, rowSecurityApplies, count, arraysCarryColumns)
                .Should().Be(Enum.Parse<BulkWriteMechanism>(expected));
    }

    // Spec 0090, FR-035: the check is asked where its answer decides between the direct copy and staging, so before
    // every copy, and never for a call that takes the arrays or an upsert.
    [Theory]
    [InlineData("Insert", 10, true, false)]
    [InlineData("Insert", 2_000, true, false)]
    [InlineData("Insert", 2_001, true, true)]
    [InlineData("Insert", null, true, true)]
    [InlineData("Insert", 10, false, true)]
    [InlineData("Upsert", 10, true, false)]
    [InlineData("Upsert", 4_001, true, false)]
    [InlineData("Upsert", null, false, false)]
    public void AsksRowSecurity_ExactlyWhereTheAnswerDecides(string verb, int? count, bool arraysCarryColumns, bool asks) {
        var parsed = Enum.Parse<BulkWriteVerb>(verb);
        BulkWriteExecutor.AsksRowSecurity(parsed, readBack: false, count, arraysCarryColumns).Should().Be(asks);
        if (!asks) return;

        BulkWriteExecutor.Choose(parsed, readBack: false, false, count, arraysCarryColumns)
            .Should().Be(BulkWriteMechanism.Direct);
        BulkWriteExecutor.Choose(parsed, readBack: false, true, count, arraysCarryColumns)
            .Should().Be(BulkWriteMechanism.Staged);
    }

    // Spec 0090, FR-029: every verb, with and without read-back, sends a list of 1,000 rows in one statement.
    [Theory]
    [InlineData("Insert", false)]
    [InlineData("Insert", true)]
    [InlineData("Upsert", false)]
    [InlineData("Upsert", true)]
    public void ArraysUpTo_IsAtLeastTheThousandRowsTheSpecPromises(string verb, bool readBack) {
        BulkWriteExecutor.ArraysUpTo(Enum.Parse<BulkWriteVerb>(verb), readBack).Should().BeGreaterThanOrEqualTo(1_000);
    }

    [Fact]
    public void AnArrayColumn_SendsItsTypeThroughStaging_EveryOtherShapeTravelsAsArrays() {
        using var context = BulkOperationsFixture.CreateOfflineContext();

        BulkCopyPlan<BulkOrder>.Create(context).ArrayColumns.Should().BeNull("Tags is a text[] column");
        BulkCopyPlan<BulkValueRow>.Create(context).ArrayColumns.Should().HaveCount(18);
        BulkCopyPlan<BulkShipment>.Create(context).ArrayColumns.Should().HaveCount(6);
        BulkCopyPlan<BulkDog>.Create(context).ArrayColumns.Should().HaveCount(4, "Id, Name, the discriminator, FavoriteToy");
    }
}

/// <summary>FR-029 against real PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class BulkMechanismIntegrationTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Two counts over the call: the statements Npgsql traces under a root activity of this test's own, and the rows
    // inserted into pg_class in the transaction (pg_stat_xact_sys_tables counts the current transaction's own
    // activity, so a CREATE TABLE of the call shows there and nothing of another session does). The forced staged
    // run checks that both counts see what they are meant to see; the forced direct one is the check and the copy.
    [Theory]
    [InlineData("Upsert", null, 1, false)]
    [InlineData("Upsert", "Staged", 4, true)]
    [InlineData("Insert", null, 1, false)]
    [InlineData("Insert", "Staged", 4, true)]
    [InlineData("Insert", "Direct", 2, false)]
    public async Task Spec0090_FR029_ACallOfAThousandEntities_IsOneStatementAndCreatesNoTable(
        string verb,
        string? mechanism,
        int statements,
        bool createsTable) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Guid.CreateVersion7().ToString("N");
        var counters = Enumerable.Range(0, 1_000)
            .Select(i => new BulkCounter { Id = Guid.CreateVersion7(), Key = $"fr029-{run}-{i}", Count = i })
            .ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var before = await CatalogInsertsAsync(context);

        using var collector = new ActivityCollector("Npgsql");
        long written;
        ActivityTraceId trace;
        using (var root = new Activity($"bulk-fr029-{run}").Start()) {
            trace = root.TraceId;
            written = verb == "Insert"
                ? await context.Counters.ExecuteInsertAsync(counters, Ct)
                : await context.Counters.ExecuteUpsertAsync(counters, Ct);
        }

        var after = await CatalogInsertsAsync(context);
        await transaction.CommitAsync(Ct);

        written.Should().Be(1_000);
        collector.Activities.Count(a => a.TraceId == trace).Should().Be(statements);
        (after > before).Should().Be(createsTable);
    }

    // Spec 0152, FR-006: the verbs begin their own transaction, which a context on the session refuses to begin through
    // EF Core. A staged insert of more than one statement, whose last one fails on a key that is taken.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Spec0152_FR006_ABulkVerbOnAContextOnTheSession_WritesAllRowsOrNone(bool insideAUnitOfWork, bool open) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var run = Guid.CreateVersion7().ToString("N");
        BulkCounter Counter(string name) {
            return new BulkCounter { Id = Guid.CreateVersion7(), Key = $"fr006-{run}-{name}", Count = 1 };
        }

        var taken = Counter("taken");
        await using (var seed = fixture.CreateContext())
            await seed.Counters.ExecuteInsertAsync([taken], Ct);

        await using (var host = new SqlSessionTestHost<BulkInsertDbContext>(fixture.ConnectionString)) {
            await using var session = host.CreateScope();
            var context = session.Context;
            using var forced = BulkMechanisms.Force(context, "Staged");
            if (open) await context.Database.OpenConnectionAsync(Ct);
            var state = context.Database.GetDbConnection().State;

            await using (var scope = insideAUnitOfWork
                             ? await session.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                             : null) {
                var failing = () => context.Counters.ExecuteInsertAsync(
                    [Counter("lost"), new BulkCounter { Id = taken.Id, Key = $"fr006-{run}-again", Count = 1 }], Ct);
                await failing.Should().ThrowAsync<PostgresException>();
            }

            context.Database.CurrentTransaction.Should().BeNull();
            context.Database.GetDbConnection().State.Should().Be(insideAUnitOfWork ? ConnectionState.Open : state);

            await using (var scope = insideAUnitOfWork
                             ? await session.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                             : null) {
                (await context.Counters.ExecuteInsertAsync([Counter("one"), Counter("two")], Ct)).Should().Be(2);
                if (scope is not null) await scope.CommitAsync(Ct);
            }

            context.Database.CurrentTransaction.Should().BeNull();
        }

        await using var verify = fixture.CreateContext();
        (await verify.Counters.Where(c => c.Key.StartsWith("fr006-" + run)).Select(c => c.Key).Order().ToListAsync(Ct))
            .Should().Equal($"fr006-{run}-one", $"fr006-{run}-taken", $"fr006-{run}-two");
    }

    private static async Task<long> CatalogInsertsAsync(BulkInsertDbContext context) {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT n_tup_ins FROM pg_stat_xact_sys_tables WHERE relname = 'pg_class'";
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
