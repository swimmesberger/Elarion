using System.Data.Common;
using AwesomeAssertions;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Declared queries in a batch (spec 0103, FR-028 to FR-031), on every supported database.</summary>
public abstract partial class SqlBatchTests {
    [Fact]
    public async Task EveryDeclaredQuery_AnswersInABatch_WhatItAnswersOnTheSession() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b", "c");
        await using var session = NewSession();

        var batch = session.CreateBatch();
        var rows = BatchQueries.Rows(batch, Run);
        var noRows = BatchQueries.Rows(batch, "none");
        var found = BatchQueries.Find(batch, Run, "b");
        var notFound = BatchQueries.Find(batch, Run, "z");
        var got = BatchQueries.Get(batch, Run, "b");
        var amount = BatchQueries.FindAmount(batch, Run, "c");
        var noAmount = BatchQueries.FindAmount(batch, Run, "z");
        var count = BatchQueries.Count(batch, Run);
        var name = BatchQueries.NameOrNull(batch, Run, "a");
        var noName = BatchQueries.NameOrNull(batch, Run, "z");
        var names = BatchQueries.Names(batch, Run);
        var bigNames = BatchQueries.BigNames(batch, Run);
        var summaries = BatchQueries.Summaries(batch, Run);
        var summary = BatchQueries.FindSummary(batch, Run, "a");
        var noSummary = BatchQueries.FindSummary(batch, Run, "z");
        var oneSummary = BatchQueries.GetSummary(batch, Run, "a");
        var total = BatchQueries.Total(batch, Run);
        var noTotal = BatchQueries.Total(batch, "none");
        await batch.RunAsync(Ct);

        rows.Value.Should().Equal(await BatchQueries.Rows(session, Run, Ct)).And.HaveCount(3);
        noRows.Value.Should().BeEmpty();
        found.Value.Should().Be(await BatchQueries.Find(session, Run, "b", Ct)).And.NotBeNull();
        notFound.Value.Should().BeNull();
        got.Value.Should().Be(await BatchQueries.Get(session, Run, "b", Ct));
        amount.Value.Should().Be(await BatchQueries.FindAmount(session, Run, "c", Ct));
        amount.Value!.Value.Amount.Should().Be(3);
        noAmount.Value.Should().BeNull();
        count.Value.Should().Be(await BatchQueries.Count(session, Run, Ct)).And.Be(3);
        name.Value.Should().Be(await BatchQueries.NameOrNull(session, Run, "a", Ct)).And.Be("a");
        noName.Value.Should().BeNull();
        names.Value.Should().Equal(await BatchQueries.Names(session, Run, Ct)).And.Equal("a", "b", "c");
        bigNames.Value.Should().Equal(await BatchQueries.BigNames(session, Run, Ct)).And.Equal(null, "b", "c");
        summaries.Value.Should().Equal(await BatchQueries.Summaries(session, Run, Ct)).And.HaveCount(3);
        summary.Value.Should().Be(await BatchQueries.FindSummary(session, Run, "a", Ct)).And.NotBeNull();
        noSummary.Value.Should().BeNull();
        oneSummary.Value.Should().Be(new BatchSummary("a", 1));
        total.Value.Should().Be(await BatchQueries.Total(session, Run, Ct)).And.Be(new BatchTotal(Run, 6));
        noTotal.Value.Should().BeNull();
    }

    [Fact]
    public async Task DeclaredWrites_RunBetweenHandWrittenStatements_InTheirOrder() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b");
        await using var session = NewSession();

        var batch = session.CreateBatch();
        var changed = BatchQueries.Add(batch, Run, 10);
        var returned = BatchQueries.AddReturning(batch, Run, "a", 1);
        var missed = BatchQueries.AddReturning(batch, Run, "z", 1);
        var amounts = batch.QueryValues<int>($"SELECT amount FROM batch_rows WHERE run = {Run} ORDER BY name");
        var deleted = batch.Delete(Run, "a");
        var left = BatchQueries.Names(batch, Run);
        await batch.RunAsync(Ct);

        changed.Value.Should().Be(2);
        returned.Value.Should().Be(12);
        missed.Value.Should().BeNull();
        amounts.Value.Should().Equal(12, 12);
        deleted.Position.Should().Be(5);
        left.Value.Should().Equal("b");
    }

    [Fact]
    public async Task OptionalFilters_RunTheVariantOfTheValuesEachCallHad() {
        SkipUnlessAvailable();
        await SeedAsync("a", "b", "c");
        await using var session = NewSession();
        (string? Name, int? AtLeast)[] searches = [(null, null), ("b", null), (null, 2), ("a", 2), ("c", 3)];

        var batch = session.CreateBatch();
        var results = searches.Select(s => BatchQueries.Search(batch, Run, s.Name, s.AtLeast)).ToList();
        await batch.RunAsync(Ct);

        for (var i = 0; i < searches.Length; i++)
            results[i].Value.Should().Equal(
                await BatchQueries.Search(session, Run, searches[i].Name, searches[i].AtLeast, Ct));
        results.Select(r => r.Value.Count).Should().Equal(3, 1, 2, 0, 1);
    }

    [Fact]
    public async Task ADeclaredQueryThatFails_IsNamed_WithItsTextAndNoValue() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        BatchQueries.Count(batch, Run);
        var missing = BatchQueries.Get(batch, Run, "secret");

        var run = () => batch.RunAsync(Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("returned no row").And.Contain("statement 2 of the batch")
            .And.Contain("name = @name").And.NotContain("secret");
        batch.Failed.Should().BeSameAs(missing);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ADeclaredWriteTheDatabaseRefuses_IsNamed_AndTakesTheOthersBack(int position) {
        SkipUnlessAvailable();
        await SeedAsync("taken");
        await using var session = NewSession();
        var batch = session.CreateBatch();
        var results = new List<SqlBatchResult>();
        for (var i = 0; i < 3; i++)
            results.Add(BatchQueries.Insert(batch, Guid.CreateVersion7(), Run, i == position ? "taken" : "n" + i));

        var run = () => batch.RunAsync(Ct);

        await run.Should().ThrowAsync<DbException>();
        batch.Failed.Should().BeSameAs(results[position]);
        (await StoredAsync()).Should().Equal("taken");
    }

    [Fact]
    public async Task ADeclaredQuery_CannotBeAdded_AfterTheBatchHasRun() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var batch = session.CreateBatch();
        await batch.RunAsync(Ct);

        var add = () => BatchQueries.Count(batch, Run);

        add.Should().Throw<InvalidOperationException>().WithMessage("*runs once*");
    }

    [Fact]
    public async Task AListener_SeesADeclaredQueryAsItIsWritten() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var connection = await session.GetConnectionAsync(Ct);
        var seen = new BatchListener(connection);
        var batch = session.CreateBatch();
        BatchQueries.Count(batch, Run);
        BatchQueries.Search(batch, Run, null, 2);

        using (SqlCommandListeners.Add(seen)) await batch.RunAsync(Ct);

        seen.Commands.Should().HaveCount(2);
        seen.Commands[0].Should().Be($"SELECT count(*) FROM batch_rows WHERE run = @run [{Run}]");
        seen.Commands[1].Should().Contain("(TRUE) AND (amount >= @atLeast)").And.EndWith($"[{Run}, 2]");
    }
}
