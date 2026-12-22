using System.Data;
using System.Linq.Expressions;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// Spec 0090, FR-019 to FR-021: the grammar of the <c>(stored, incoming) =&gt; …</c> lambdas of an upsert, against
/// real PostgreSQL through the arrays and the staged mechanism. C# is the oracle: each value and each condition is
/// also compiled and run on the stored and the incoming instance, and the database must answer what C# answers,
/// nulls included. Refused expressions fail before the connection is used.
/// </summary>
[Trait("Category", "Integration")]
public sealed class UpsertExpressionTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 7, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Hostile = "it's; DROP TABLE bulk_expr.bulk_scores; --";

    /// <summary>The stored row: some values null where the incoming row's are not, and the other way round.</summary>
    internal static BulkScore StoredScore() {
        return new BulkScore {
            Id = Guid.CreateVersion7(), Key = $"score-{Guid.CreateVersion7():N}", Hits = 2, Total = 20, Ratio = 0.5,
            Price = 1.25m, Best = null, Worst = 4, Active = true, Flag = null, Label = "same", Note = null,
            Status = BulkOrderStatus.Shipped, Level = BulkOrderStatus.Submitted, Stage = null, CreatedAt = T0,
            SeenAt = null, Points = 7, Alias = 5, Stats = new ScoreStats { Wins = 1, Streak = null }
        };
    }

    internal static BulkScore IncomingScore(BulkScore stored) {
        return new BulkScore {
            Id = stored.Id, Key = stored.Key, Hits = 3, Total = 30, Ratio = 1.5, Price = 2.5m, Best = 5, Worst = null,
            Active = false, Flag = true, Label = "same", Note = null, Status = BulkOrderStatus.Draft,
            Level = BulkOrderStatus.Shipped, Stage = BulkOrderStatus.Draft, CreatedAt = T0.AddHours(1), SeenAt = T0,
            Points = 9, Alias = 6, Stats = new ScoreStats { Wins = 2, Streak = 3 }
        };
    }

    private async Task<(BulkScore Stored, BulkScore Incoming, BulkScore Read, long Written)> UpsertOneAsync(
        string mechanism,
        Action<UpsertBuilder<BulkScore>> configure) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = StoredScore();
        await using (var seed = fixture.CreateContext()) await seed.Scores.ExecuteInsertAsync([stored], Ct);

        var incoming = IncomingScore(stored);
        long written;
        await using (var context = fixture.CreateContext()) {
            using var forced = BulkMechanisms.Force(context, mechanism);
            written = await context.Scores.ExecuteUpsertAsync([incoming], configure, Ct);
        }

        await using var verify = fixture.CreateContext();
        var read = await verify.Scores.AsNoTracking().SingleAsync(s => s.Id == stored.Id, Ct);
        return (stored, incoming, read, written);
    }

    private async Task ValuesAsync<T>(
        string mechanism,
        Expression<Func<BulkScore, T>> target,
        Func<BulkScore, T> read,
        params Expression<Func<BulkScore, BulkScore, T>>[] values) {
        foreach (var value in values) {
            var (stored, incoming, row, _) = await UpsertOneAsync(mechanism, u => u.SetProperty(target, value));
            read(row).Should().Be(value.Compile()(stored, incoming), $"the database computes '{value}' as C# does");
        }
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public Task Spec0090_FR019_AValueComputesAsCSharpDoes(string mechanism) {
        var bonus = 10;
        int? none = null;
        var shipped = BulkOrderStatus.Shipped;
        return ValuesAsync<int?>(mechanism, s => s.Result, s => s.Result,
            (stored, incoming) => stored.Hits + incoming.Hits,
            (stored, incoming) => stored.Hits - incoming.Hits,
            (stored, incoming) => stored.Hits * incoming.Hits,
            (stored, incoming) => incoming.Hits / stored.Hits,
            (stored, incoming) => -stored.Hits,
            (stored, incoming) => -(-incoming.Hits),
            (stored, incoming) => stored.Hits - -incoming.Hits,
            (stored, incoming) => stored.Hits + 100,
            (stored, incoming) => stored.Hits + bonus,
            (stored, incoming) => 7,
            (stored, incoming) => none,
            (stored, incoming) => null,
            (stored, incoming) => bonus + 1,
            (stored, incoming) => stored.Best + incoming.Best,
            (stored, incoming) => stored.Worst + incoming.Hits,
            (stored, incoming) => stored.Best ?? incoming.Hits,
            (stored, incoming) => stored.Best ?? incoming.Worst ?? 7,
            (stored, incoming) => incoming.Hits > stored.Hits ? incoming.Hits : stored.Hits,
            (stored, incoming) => stored.Best == null ? null : 1,
            (stored, incoming) => stored.Best.HasValue ? stored.Best.Value : -1,
            (stored, incoming) => stored.Worst!.Value * 2,
            (stored, incoming) => stored.Stats.Wins + incoming.Stats.Wins,
            (stored, incoming) => stored.Stats.Streak ?? incoming.Stats.Streak,
            (stored, incoming) => stored.Alias + incoming.Alias,
            (stored, incoming) => stored.Level < incoming.Level ? 1 : 0,
            (stored, incoming) => stored.Status == BulkOrderStatus.Shipped ? 1 : 0,
            (stored, incoming) => stored.Status == shipped ? 1 : 0,
            (stored, incoming) => stored.Status == incoming.Status ? 1 : 0,
            (stored, incoming) => stored.Best == incoming.Best ? 1 : 0,
            (stored, incoming) => stored.Note == incoming.Note ? 1 : 0,
            (stored, incoming) => stored.Best != incoming.Best ? 1 : 0,
            (stored, incoming) => stored.Active && !incoming.Active ? 1 : 0);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_AnOrderedComparisonWithANull_IsFalse_SoItsNegationIsTrue(string mechanism) {
        // In SQL, NULL < 5 is NULL and NOT NULL is NULL again; in C#, null < 5 is false and !false is true.
        await ValuesAsync<int?>(mechanism, s => s.Result, s => s.Result,
            (stored, incoming) => stored.Best < incoming.Best ? 1 : 0,
            (stored, incoming) => !(stored.Best < incoming.Best) ? 1 : 0,
            (stored, incoming) => !(stored.Best >= incoming.Best) && !(stored.Best < incoming.Best) ? 1 : 0);

        var (_, _, read, written) = await UpsertOneAsync(mechanism, u => u
            .SetProperty(s => s.Result, 1)
            .Where((stored, incoming) => !(stored.Best < incoming.Best)));
        written.Should().Be(1);
        read.Result.Should().Be(1, "!(null < 5) is true in C#, so the condition lets the update through");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public Task Spec0090_FR019_ABooleanValueKeepsCSharpsLiftedNulls(string mechanism) {
        return ValuesAsync<bool?>(mechanism, s => s.Outcome, s => s.Outcome,
            (stored, incoming) => !stored.Flag,
            (stored, incoming) => !incoming.Flag,
            (stored, incoming) => stored.Flag,
            (stored, incoming) => stored.Flag ?? incoming.Active,
            (stored, incoming) => stored.Best < incoming.Best,
            (stored, incoming) => stored.SeenAt < incoming.SeenAt,
            (stored, incoming) => stored.Flag == incoming.Flag);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_ArithmeticOnOtherNumberTypes_AndTheCompilersWideningConversions(string mechanism) {
        var (_, _, read, _) = await UpsertOneAsync(mechanism, u => u
            .SetProperty(s => s.Total, (stored, incoming) => stored.Total + incoming.Hits)
            .SetProperty(s => s.Ratio, (stored, incoming) => (double)incoming.Hits / stored.Hits)
            .SetProperty(s => s.Price, (stored, incoming) => stored.Price * 2 + incoming.Price));

        read.Total.Should().Be(23);
        read.Ratio.Should().Be(1.5, "the widening to double divides as floating point, not as integers");
        read.Price.Should().Be(5.00m);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR018_FR019_AConditionDecidesAsCSharpDoes(string mechanism) {
        var threshold = 2;
        var enabled = true;
        var status = BulkOrderStatus.Shipped;
        var label = "same";
        Expression<Func<BulkScore, BulkScore, bool>>[] conditions = [
            (stored, incoming) => incoming.Hits > stored.Hits,
            (stored, incoming) => incoming.Hits < stored.Hits,
            (stored, incoming) => incoming.Hits >= stored.Hits,
            (stored, incoming) => incoming.Hits <= stored.Hits,
            (stored, incoming) => stored.Hits == incoming.Hits,
            (stored, incoming) => stored.Hits != incoming.Hits,
            (stored, incoming) => stored.Hits > threshold,
            (stored, incoming) => stored.Hits >= threshold,
            (stored, incoming) => enabled,
            (stored, incoming) => incoming.CreatedAt > stored.CreatedAt,
            (stored, incoming) => incoming.Price >= stored.Price,
            (stored, incoming) => incoming.Ratio < stored.Ratio,
            (stored, incoming) => stored.Total + incoming.Hits > 22,
            (stored, incoming) => (stored.Best ?? 0) + incoming.Hits > 2,
            (stored, incoming) => stored.Active && incoming.Active,
            (stored, incoming) => stored.Active || incoming.Active,
            (stored, incoming) => !stored.Active,
            (stored, incoming) => incoming.Active,
            (stored, incoming) => stored.Flag == true,
            (stored, incoming) => incoming.Flag == true,
            (stored, incoming) => stored.Flag ?? true,
            (stored, incoming) => !(stored.Flag ?? false),
            (stored, incoming) => stored.Flag != incoming.Flag,
            (stored, incoming) => stored.Note == null,
            (stored, incoming) => stored.Note != null,
            (stored, incoming) => stored.Note == incoming.Note,
            (stored, incoming) => stored.Label == incoming.Label,
            (stored, incoming) => stored.Label == label,
            (stored, incoming) => stored.Label == Hostile,
            (stored, incoming) => stored.Status == BulkOrderStatus.Shipped,
            (stored, incoming) => stored.Status != incoming.Status,
            (stored, incoming) => stored.Status == status,
            (stored, incoming) => stored.Level < incoming.Level,
            (stored, incoming) => stored.Level == BulkOrderStatus.Submitted,
            (stored, incoming) => stored.Stage == null,
            (stored, incoming) => incoming.Stage == BulkOrderStatus.Draft,
            (stored, incoming) => stored.Stage == incoming.Stage,
            (stored, incoming) => stored.Stage < incoming.Stage,
            (stored, incoming) => stored.Best < incoming.Best,
            (stored, incoming) => !(stored.Best < incoming.Best),
            (stored, incoming) => stored.Best > incoming.Best || stored.Best <= incoming.Best,
            (stored, incoming) => stored.SeenAt < incoming.SeenAt,
            (stored, incoming) => !(stored.SeenAt < incoming.SeenAt),
            (stored, incoming) => stored.Best.HasValue,
            (stored, incoming) => !stored.Best.HasValue,
            (stored, incoming) => stored.Worst.HasValue && stored.Worst.Value > 3,
            (stored, incoming) => stored.Stats.Streak == incoming.Stats.Streak,
            (stored, incoming) => stored.Stats.Wins < incoming.Stats.Wins,
            (stored, incoming) => stored.Alias < incoming.Alias,
            (stored, incoming) => (incoming.Hits > stored.Hits ? incoming.Hits : 0) > 2
        ];

        foreach (var condition in conditions) {
            var (stored, incoming, read, written) = await UpsertOneAsync(mechanism, u => u
                .SetProperty(s => s.Result, 1)
                .Where(condition));
            var expected = condition.Compile()(stored, incoming);

            written.Should().Be(expected ? 1 : 0, $"'{condition}' is {expected} in C#");
            read.Result.Should().Be(expected ? 1 : null, $"'{condition}' is {expected} in C#");
        }
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_TheStoredRowsColumnsTheInsertLeavesToTheDatabase_CanBeRead(string mechanism) {
        var before = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var (_, _, read, written) = await UpsertOneAsync(mechanism, u => u
            .SetProperty(s => s.Result, 1)
            .Where((stored, incoming) => stored.Stamp > before));

        written.Should().Be(1, "the stored row's default is now(), after 2000");
        read.Result.Should().Be(1);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR020_AValueThatUsesACapturedVariable_UsesItsValue(string mechanism) {
        var label = Hostile;
        var (_, _, read, _) = await UpsertOneAsync(mechanism, u => u
            .SetProperty(s => s.Label, (stored, incoming) => label)
            .SetProperty(s => s.Note, (stored, incoming) => stored.Label == "same" ? label : null)
            .Where((stored, incoming) => stored.Label != label));

        read.Label.Should().Be(Hostile, "the captured string arrives as data");
        read.Note.Should().Be(Hostile);
    }

    [Fact]
    public void Spec0090_FR020_AValueThatUsesACapturedVariable_NeverBecomesPartOfTheStatementsText() {
        var label = Hostile;
        var shape = Validate(u => u
            .SetProperty(s => s.Label, (stored, incoming) => label)
            .SetProperty(s => s.Hits, (stored, incoming) => stored.Hits + 42)
            .Where((stored, incoming) => stored.Label != label));

        var label_ = shape.Assignments.Single(a => a.Column == "Label").Value;
        Render(label_).Should().Be("$1");
        label_.Parameters.Single().Value.Should().Be(Hostile);
        var hits = shape.Assignments.Single(a => a.Column == "Hits").Value;
        Render(hits).Should().Be("(bulk_expr.bulk_scores.\"Hits\" + $1)", "the stored row is the target table, by its own name");
        hits.Parameters.Single().Value.Should().Be(42, "a literal is a parameter too");
        Render(shape.Condition!).Should().Be("(bulk_expr.bulk_scores.\"Label\" IS DISTINCT FROM $1)");
        shape.Condition!.Parameters.Single().Value.Should().Be(Hostile);
    }

    [Fact]
    public void Spec0090_FR019_AnEnumConstantMeetsThePropertysConverter() {
        var shape = Validate(u => u.SetProperty(s => s.Result, 1).Where((stored, incoming) =>
            stored.Status == BulkOrderStatus.Shipped && stored.Level == BulkOrderStatus.Submitted));

        shape.Condition!.Parameters.Select(p => p.Value).Should()
            .Equal(BulkOrderStatus.Shipped, BulkOrderStatus.Submitted);
        shape.Condition.Parameters[0].Mapping.Converter.Should().NotBeNull("Status is stored as text");
        shape.Condition.Parameters[0].Mapping.Converter!.ConvertToProvider(BulkOrderStatus.Shipped).Should().Be("Shipped");
    }

    [Fact]
    public async Task Spec0090_FR021_AValueOrConditionThatCallsAMethodReadsANavigationOrDoesArithmeticOnAConvertedProperty_FailsNamingTheExpression() {
        await RefusedAsync(u => u.SetProperty(s => s.Label, (stored, incoming) => incoming.Label.ToUpper()),
            "*'incoming.Label.ToUpper()'*calls a method*");
        await RefusedAsync(u => u.SetProperty(s => s.Hits, (stored, incoming) => Math.Max(stored.Hits, incoming.Hits)),
            "*'Max(stored.Hits, incoming.Hits)'*calls a method*");
        await RefusedAsync(u => u.Where((stored, incoming) => incoming.Team!.Name == "x"),
            "*'incoming.Team.Name'*'Team' is a navigation*");
        await RefusedAsync(u => u.SetProperty(s => s.Points, (stored, incoming) => stored.Points + incoming.Points),
            "*'(stored.Points + incoming.Points)'*value converter*");
    }

    [Fact]
    public async Task Spec0090_FR021_EveryOtherExpressionOutsideTheGrammar_IsRefusedBeforeTheConnectionIsUsed() {
        var settings = new ScoreSettings { Bonus = 1 };
        await RefusedAsync(u => u.Where((stored, incoming) => stored.Status < incoming.Status),
            "*'(Convert(stored.Status, Int32) < Convert(incoming.Status, Int32))'*value converter*order*");
        await RefusedAsync(u => u.SetProperty(s => s.Label, (stored, incoming) => stored.Label + incoming.Label),
            "*'(stored.Label + incoming.Label)'*concatenates strings*");
        await RefusedAsync(u => u.SetProperty(s => s.Hits, (stored, incoming) => stored.Hits + settings.Bonus),
            "*.settings.Bonus'*reads the property 'Bonus'*");
        await RefusedAsync(u => u.Where((stored, incoming) => stored.Stamp < DateTimeOffset.UtcNow),
            "*'DateTimeOffset.UtcNow'*reads the property 'UtcNow'*");
        await RefusedAsync(u => u.SetProperty(s => s.Result, (stored, incoming) => stored.Hits % 2),
            "*'(stored.Hits % 2)'*Modulo*");
        await RefusedAsync(u => u.SetProperty(s => s.Result, (stored, incoming) => (int)stored.Total),
            "*'Convert(stored.Total, Int32)'*conversion from 'Int64' to 'Int32'*");
        await RefusedAsync(u => u.Where((stored, incoming) => incoming.Stamp > stored.Stamp),
            "*'incoming.Stamp'*insert does not write 'Stamp'*");
        await RefusedAsync(u => u.Where((stored, incoming) => stored == incoming), "*uses a row as a whole*");
        await RefusedAsync(u => u.Where((stored, incoming) => stored.Stats == incoming.Stats),
            "*'stored.Stats'*complex property as a whole*");
        await RefusedAsync(u => u.SetProperty(s => s.Result, (stored, incoming) => stored.Key.Length),
            "*'stored.Key.Length'*member of the property 'Key'*");
        await RefusedAsync(u => u.SetProperty(s => s.Result, (stored, incoming) => stored.Hits & incoming.Hits),
            "*'(stored.Hits & incoming.Hits)'*And*");
        await RefusedAsync(u => u.Where((stored, incoming) => stored.Id.CompareTo(incoming.Id) > 0),
            "*calls a method*");
    }

    private static async Task RefusedAsync(Action<UpsertBuilder<BulkScore>> configure, string message) {
        await using var context = BulkOperationsFixture.CreateOfflineContext();
        var act = async () => await context.Scores.ExecuteUpsertAsync([StoredScore()], configure, Ct);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage(message);
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed, "nothing was sent");
    }

    private static BulkWriteShape Validate(Action<UpsertBuilder<BulkScore>> configure) {
        using var context = BulkOperationsFixture.CreateOfflineContext();
        var builder = new UpsertBuilder<BulkScore>();
        configure(builder);
        return BulkWriteValidator.Validate(BulkInsertTargetResolver.Resolve(context.Model, typeof(BulkScore)),
            builder.Build(), context.GetService<ISqlGenerationHelper>(), context.GetService<IRelationalTypeMappingSource>());
    }

    private static string Render(BulkSqlFragment fragment) {
        var sql = new System.Text.StringBuilder();
        var number = 0;
        fragment.AppendTo(sql, _ => "$" + ++number);
        return sql.ToString();
    }

    private sealed class ScoreSettings {
        public int Bonus { get; init; }
    }
}
