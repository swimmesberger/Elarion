using System.Data;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Elarion.Tests.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// <c>ExecuteInsertReadBackAsync</c> and <c>ExecuteUpsertReadBackAsync</c> (spec 0090, FR-024 to FR-027): every
/// instance whose row was written holds its stored row's primary key and the values the database generated, matched
/// to it by key or by its position in the source, never by the order of the answer. The theories run through the
/// arrays (no forced mechanism: every source here is a small list) and the staged mechanism, whose statements differ.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkReadBackTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset FixedInstant = new(2026, 7, 11, 12, 30, 45, TimeSpan.Zero);

    private static string Run() {
        return Guid.CreateVersion7().ToString("N");
    }

    private static List<BulkParent> NewParents(int count) {
        var run = Run();
        return [.. Enumerable.Range(0, count).Select(i => new BulkParent { Name = $"parent-{run}-{i:D4}" + new string('x', i % 7) })];
    }

    private static List<BulkInvoice> NewInvoices(int count, string? run = null) {
        run ??= Run();
        return [
            .. Enumerable.Range(0, count).Select(i => new BulkInvoice {
                Id = Guid.CreateVersion7(),
                Number = new DeviceCode($"inv-{run}-{i:D4}"),
                Quantity = i + 1,
                UnitPrice = 1.25m + i,
                Audit = new InvoiceAudit { Clerk = $"clerk-{i}" }
            })
        ];
    }

    // A copy of what an instance held before the call, for "left as it was".
    private static BulkInvoice Snapshot(BulkInvoice invoice) {
        return new BulkInvoice {
            Id = invoice.Id,
            Number = invoice.Number,
            Quantity = invoice.Quantity,
            UnitPrice = invoice.UnitPrice,
            Total = invoice.Total,
            Token = invoice.Token,
            Version = invoice.Version,
            Audit = new InvoiceAudit { Clerk = invoice.Audit.Clerk, CheckedAt = invoice.Audit.CheckedAt }
        };
    }

    private async Task<List<BulkInvoice>> ReadInvoicesAsync(IEnumerable<BulkInvoice> invoices) {
        var numbers = invoices.Select(i => i.Number).Distinct().ToList();
        await using var verify = fixture.CreateContext();
        return await verify.Invoices.AsNoTracking().Where(i => numbers.Contains(i.Number)).ToListAsync(Ct);
    }

    private async Task<List<BulkInvoice>> StoreInvoicesAsync(int count, string run) {
        var stored = NewInvoices(count, run);
        await using var context = fixture.CreateContext();
        await context.Invoices.ExecuteInsertAsync(stored, Ct);
        return [.. (await ReadInvoicesAsync(stored)).OrderBy(i => i.Number.Value, StringComparer.Ordinal)];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_SC005_ParentsWhoseKeysTheDatabaseGenerates_ThenTheirChildren_InTwoCallsWithoutAQuery(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var parents = NewParents(20);
        var children = parents.ToDictionary(p => p,
            p => Enumerable.Range(0, 3).Select(i => new BulkChild { Id = Guid.CreateVersion7(), Label = $"{p.Name}/{i}" })
                .ToList());

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Parents.ExecuteInsertReadBackAsync(parents, Ct)).Should().Be(20);
        foreach (var (parent, lines) in children)
        foreach (var child in lines)
            child.ParentId = parent.Id;
        (await context.Children.ExecuteInsertAsync(children.Values.SelectMany(c => c).ToList(), Ct)).Should().Be(60);

        parents.Select(p => p.Id).Should().OnlyHaveUniqueItems().And.AllSatisfy(id => id.Should().BePositive());
        context.ChangeTracker.Entries().Should().BeEmpty("read-back does not track the instances");
        await using var verify = fixture.CreateContext();
        var names = parents.Select(p => p.Name).ToList();
        (await verify.Parents.AsNoTracking().Where(p => names.Contains(p.Name)).ToListAsync(Ct))
            .Should().BeEquivalentTo(parents, "each instance holds its own row: the key, the token, the length, the time");
        var stored = await verify.Children.AsNoTracking()
            .Join(verify.Parents, c => c.ParentId, p => p.Id, (c, p) => new { c.Label, Parent = p.Name })
            .Where(x => names.Contains(x.Parent)).ToListAsync(Ct);
        stored.Should().HaveCount(60).And.AllSatisfy(x => x.Label.Should().StartWith(x.Parent + "/"));
    }

    // The source is in the reverse order of the names; each instance is checked against the row its key names, by
    // its name, its random token and the length the database computed from the name (which varies between rows).
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR025_TheMergeInsert_AssignsEachInstanceItsOwnRow_WhateverOrderTheDatabaseAnswers(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var parents = NewParents(200).OrderByDescending(p => p.Name, StringComparer.Ordinal).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Parents.ExecuteInsertReadBackAsync(parents, Ct)).Should().Be(200);

        await using var verify = fixture.CreateContext();
        var ids = parents.Select(p => p.Id).ToList();
        var rows = await verify.Parents.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, Ct);
        rows.Should().HaveCount(200);
        foreach (var parent in parents) {
            rows[parent.Id].Name.Should().Be(parent.Name);
            parent.Token.Should().Be(rows[parent.Id].Token).And.NotBeNull();
            parent.NameLength.Should().Be(parent.Name.Length);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR024_AKeyTheDatabaseGeneratesByADefault_IsReadBack_AndTheMergeRanTheTrigger(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var tickets = Enumerable.Range(0, 30).Select(i => new BulkTicket { Subject = $"ticket-{run}-{i}" }).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Tickets.ExecuteInsertReadBackAsync(tickets, Ct)).Should().Be(30);

        tickets.Select(t => t.Id).Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty);
        tickets.Should().AllSatisfy(t => t.Stamp.Should().Be("trigger:" + t.Subject,
            "the BEFORE INSERT trigger fires for the MERGE insert, and RETURNING answers its row"));
        await using var verify = fixture.CreateContext();
        var ids = tickets.Select(t => t.Id).ToList();
        (await verify.Tickets.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(Ct))
            .Should().BeEquivalentTo(tickets);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR024_AClientKey_WithADefault_AComputedColumn_TheRowVersion_AndAComplexMembersDefault(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var invoices = NewInvoices(25);
        var ids = invoices.Select(i => i.Id).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Invoices.ExecuteInsertReadBackAsync(invoices, Ct)).Should().Be(25);

        invoices.Select(i => i.Id).Should().Equal(ids, "the key the application assigned is the stored one");
        invoices.Should().AllSatisfy(i => {
            i.Token.Should().NotBeNull("the random default came back through the converter");
            i.Total.Should().Be(i.Quantity * i.UnitPrice);
            i.Version.Should().NotBe(0u);
            i.Audit.CheckedAt.Should().NotBe(default);
        });
        invoices.Select(i => i.Token).Should().OnlyHaveUniqueItems();
        (await ReadInvoicesAsync(invoices)).Should().BeEquivalentTo(invoices);
    }

    // The statement orders the rows by the match key; the source is in the reverse order, half of it stored before.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR025_AnUpsertInReverseKeyOrder_AssignsEachInstanceItsOwnRow(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var stored = await StoreInvoicesAsync(20, run);
        var incoming = NewInvoices(40, run)
            .OrderByDescending(i => i.Number.Value, StringComparer.Ordinal).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Invoices.ExecuteUpsertReadBackAsync(incoming, u => u.Match(i => i.Number), Ct)).Should().Be(40);

        var rows = (await ReadInvoicesAsync(incoming)).ToDictionary(i => i.Number);
        incoming.Should().BeEquivalentTo(rows.Values);
        foreach (var invoice in incoming) {
            invoice.Id.Should().Be(rows[invoice.Number].Id);
            invoice.Token.Should().Be(rows[invoice.Number].Token);
        }

        var before = stored.ToDictionary(i => i.Number);
        incoming.Where(i => before.ContainsKey(i.Number)).Should().HaveCount(20).And.AllSatisfy(i => {
            i.Id.Should().Be(before[i.Number].Id, "a stored row keeps its key, and the instance is given it");
            i.Token.Should().Be(before[i.Number].Token, "the update does not write a column left to the database");
            i.Version.Should().NotBe(before[i.Number].Version, "the updated row has a new version");
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR026_DoNothing_LeavesTheInstancesOfStoredRows_AndAssignsTheNewOnes(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var stored = await StoreInvoicesAsync(5, run);
        var incoming = NewInvoices(8, run);
        var before = incoming.Select(Snapshot).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Invoices.ExecuteUpsertReadBackAsync(incoming, u => u.Match(i => i.Number).DoNothing(), Ct))
            .Should().Be(3);

        incoming.Take(5).Should().BeEquivalentTo(before.Take(5), "DoNothing left their rows");
        var rows = (await ReadInvoicesAsync(incoming)).ToDictionary(i => i.Number);
        rows.Values.Where(r => stored.Any(s => s.Id == r.Id)).Should().BeEquivalentTo(stored);
        incoming.Skip(5).Should().AllSatisfy(i => i.Should().BeEquivalentTo(rows[i.Number]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR026_ARowTheConditionTurnsDown_LeavesItsInstance_TheOthersAreAssigned(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var stored = await StoreInvoicesAsync(6, run);
        var incoming = NewInvoices(9, run);
        // Three stored ones arrive with a lower quantity than stored, three with a higher, three are new.
        for (var i = 0; i < 6; i++) incoming[i].Quantity = i < 3 ? 0 : 100;
        var before = incoming.Select(Snapshot).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Invoices.ExecuteUpsertReadBackAsync(incoming, u => u
            .Match(i => i.Number)
            .Where((stored, incoming) => incoming.Quantity > stored.Quantity), Ct);

        written.Should().Be(6, "three updated and three inserted; the three turned down are not counted");
        incoming.Take(3).Should().BeEquivalentTo(before.Take(3));
        var rows = (await ReadInvoicesAsync(incoming)).ToDictionary(i => i.Number);
        incoming.Skip(3).Should().AllSatisfy(i => i.Should().BeEquivalentTo(rows[i.Number]));
        incoming.Skip(3).Take(3).Select(i => i.Id).Should().Equal(stored.Skip(3).Select(s => s.Id));
    }

    // DoNothing inserts the first of two rows with the same key and leaves the second; read-back is true to that:
    // the first instance is assigned, the second is left as it was.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR026_DoNothingWithAKeyTwice_ReadsBackTheFirst_AndLeavesTheSecond(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var incoming = NewInvoices(4);
        incoming[3].Number = incoming[1].Number;
        incoming[3].Quantity = 99;
        var second = Snapshot(incoming[3]);

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Invoices.ExecuteUpsertReadBackAsync(incoming, u => u.Match(i => i.Number).DoNothing(), Ct))
            .Should().Be(3);

        var rows = (await ReadInvoicesAsync(incoming)).ToDictionary(i => i.Number);
        rows[incoming[1].Number].Id.Should().Be(incoming[1].Id, "the first of the two is the one inserted");
        incoming.Take(3).Should().AllSatisfy(i => i.Should().BeEquivalentTo(rows[i.Number]));
        incoming[3].Should().BeEquivalentTo(second);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR022_AnUpsertThatUpdates_WithAKeyTwice_FailsWithTheMessage_AndChangesNoInstance(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        await StoreInvoicesAsync(2, run);
        var incoming = NewInvoices(3, run);
        incoming[2].Number = incoming[0].Number;
        var before = incoming.Select(Snapshot).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.Invoices.ExecuteUpsertReadBackAsync(incoming, u => u.Match(i => i.Number), Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*holds a match key (Number) twice*"))
            .WithInnerException<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.CardinalityViolation);
        incoming.Should().BeEquivalentTo(before);
    }

    // The stored times are microseconds; the incoming ones carry ticks below that, which the wire drops. The rows are
    // matched as the database compares them, so every instance is still found.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR024_ACompositeMatchKey_GivesEachInstanceTheStoredKey_AlsoForATimeTheDatabaseTruncates(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var device = $"device-{Run()}";
        var stored = Enumerable.Range(0, 4).Select(i => new BulkReading {
            Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(i), Value = i, ReceivedAt = FixedInstant
        }).ToList();
        await using (var seed = fixture.CreateContext()) await seed.Readings.ExecuteInsertAsync(stored, Ct);

        var incoming = Enumerable.Range(0, 6).Select(i => new BulkReading {
            Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(i).AddTicks(7), Value = 100 + i,
            ReceivedAt = FixedInstant
        }).Reverse().ToList();
        var fresh = incoming.Where(r => r.At > FixedInstant.AddMinutes(3).AddTicks(7)).Select(r => r.Id).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Readings.ExecuteUpsertReadBackAsync(incoming, u => u.Match(r => new { r.DeviceId, r.At }), Ct))
            .Should().Be(6);

        await using var verify = fixture.CreateContext();
        var rows = await verify.Readings.AsNoTracking().Where(r => r.DeviceId == device).ToListAsync(Ct);
        rows.Should().HaveCount(6);
        foreach (var reading in incoming)
            reading.Id.Should().Be(rows.Single(r => r.Value == reading.Value).Id);
        incoming.Select(r => r.Id).Should().Contain(stored.Select(s => s.Id)).And.Contain(fresh);
    }

    // The database rounds 1.005 to the column's two decimals and matches it with the stored 1.01; the written row is
    // found again the same way, so the instance is given the stored key.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR025_AMatchKeyTheDatabaseRounds_IsMatchedAsTheDatabaseComparesIt(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var currency = Run();
        var stored = new BulkRate { Id = Guid.CreateVersion7(), Currency = currency, Value = 1.01m, Label = "stored" };
        await using (var seed = fixture.CreateContext()) await seed.Rates.ExecuteInsertAsync([stored], Ct);
        List<BulkRate> incoming = [
            new() { Id = Guid.CreateVersion7(), Currency = currency, Value = 1.005m, Label = "updated" },
            new() { Id = Guid.CreateVersion7(), Currency = currency, Value = 2.345m, Label = "new" }
        ];
        var freshId = incoming[1].Id;

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Rates.ExecuteUpsertReadBackAsync(incoming, u => u.Match(r => new { r.Currency, r.Value }), Ct))
            .Should().Be(2);

        incoming.Select(r => r.Id).Should().Equal(stored.Id, freshId);
        await using var verify = fixture.CreateContext();
        (await verify.Rates.AsNoTracking().Where(r => r.Currency == currency).OrderBy(r => r.Value).ToListAsync(Ct))
            .Select(r => (r.Id, r.Value, r.Label)).Should().Equal((stored.Id, 1.01m, "updated"), (freshId, 2.35m, "new"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR024_AnEntityWithNothingToReadBackButItsKey_IsWritten_AndKeepsItsValues(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var counters = Enumerable.Range(0, 10)
            .Select(i => new BulkCounter { Id = Guid.CreateVersion7(), Key = $"rb-{run}-{i}", Count = i }).ToList();
        var before = counters.Select(c => new BulkCounter { Id = c.Id, Key = c.Key, Count = c.Count }).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.Counters.ExecuteInsertReadBackAsync(counters, Ct)).Should().Be(10);
        (await context.Counters.ExecuteUpsertReadBackAsync(counters, Ct)).Should().Be(10);

        counters.Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Spec0090_FR007_AnEmptySource_AnswersZero_AndSendsNothing() {
        await using var context = BulkOperationsFixture.CreateOfflineContext();

        (await context.Parents.ExecuteInsertReadBackAsync([], Ct)).Should().Be(0);
        (await context.Invoices.ExecuteUpsertReadBackAsync([], Ct)).Should().Be(0);
        (await context.Invoices.ExecuteUpsertReadBackAsync([], u => u.Match(i => i.Number), Ct)).Should().Be(0);
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    // A unique violation on another index than the match key fails every form, and the instances are not touched:
    // nothing is assigned before the call has succeeded.
    [Theory]
    [InlineData("Insert", null)]
    [InlineData("Insert", "Staged")]
    [InlineData("Upsert", null)]
    [InlineData("Upsert", "Staged")]
    [InlineData("MergeInsert", null)]
    [InlineData("MergeInsert", "Staged")]
    public async Task Spec0090_FR009_AFailingCall_LeavesEveryInstanceAsItWas_AndStoresNothing(string call, string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Run();
        var stored = await StoreInvoicesAsync(1, run);
        var invoices = NewInvoices(10, run + "-new");
        // The last one takes the stored number: a violation of the unique index on Number, which no form arbitrates
        // (the upsert matches on the primary key).
        invoices[^1].Number = stored[0].Number;
        var invoicesBefore = invoices.Select(Snapshot).ToList();
        var parents = NewParents(10);
        parents[^1].Name = parents[0].Name;

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = call switch {
            "Insert" => async () => await context.Invoices.ExecuteInsertReadBackAsync(invoices, Ct),
            "Upsert" => async () => await context.Invoices.ExecuteUpsertReadBackAsync(invoices, Ct),
            _ => (Func<Task>)(async () => await context.Parents.ExecuteInsertReadBackAsync(parents, Ct))
        };

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        invoices.Should().BeEquivalentTo(invoicesBefore);
        parents.Should().AllSatisfy(p => {
            p.Id.Should().Be(0);
            p.Token.Should().BeNull();
        });
        (await ReadInvoicesAsync(invoices)).Should().BeEquivalentTo(stored);
        await using var verify = fixture.CreateContext();
        var names = parents.Select(p => p.Name).ToList();
        (await verify.Parents.AsNoTracking().CountAsync(p => names.Contains(p.Name), Ct)).Should().Be(0);
        context.Database.CurrentTransaction.Should().BeNull();
    }

    // A filtered unique index lets an archived row share a live row's e-mail, so two written rows answer to one key:
    // which instance each belongs to cannot be told. The call fails after its statement ran, and its own transaction
    // takes the rows back.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR025_TwoWrittenRowsOfOneKey_FailTheCall_AndItsOwnTransactionTakesThemBack(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var email = $"rb-{Run()}@example.test";
        List<BulkSubscription> incoming = [
            new() { Id = Guid.CreateVersion7(), Email = email, Seats = 1 },
            new() { Id = Guid.CreateVersion7(), Email = email, Seats = 2, ArchivedAt = FixedInstant }
        ];

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.Subscriptions.ExecuteUpsertReadBackAsync(incoming,
            u => u.Match(s => s.Email), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot tell which instance a written row belongs to*No instance was changed*");
        incoming.Should().AllSatisfy(s => s.UpdatedAt.Should().Be(default));
        await using var verify = fixture.CreateContext();
        (await verify.Subscriptions.AsNoTracking().CountAsync(s => s.Email == email, Ct)).Should().Be(0);
    }

    // Inside the context's transaction the call adds no transaction of its own; a rollback takes its rows.
    [Fact]
    public async Task Spec0090_FR009_InTheContextsTransaction_ARollbackTakesTheRows() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var parents = NewParents(5);
        await using var context = fixture.CreateContext();
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct)) {
            (await context.Parents.ExecuteInsertReadBackAsync(parents, Ct)).Should().Be(5);
            context.Database.CurrentTransaction.Should().BeSameAs(transaction);
            await transaction.RollbackAsync(Ct);
        }

        parents.Should().AllSatisfy(p => p.Id.Should().BePositive());
        var ids = parents.Select(p => p.Id).ToList();
        await using var verify = fixture.CreateContext();
        (await verify.Parents.AsNoTracking().CountAsync(p => ids.Contains(p.Id), Ct)).Should().Be(0);
    }

    // Two counts over the call, as BulkMechanismIntegrationTests takes them: the statements Npgsql traces under a root
    // activity of this test's own, and the rows inserted into pg_class in the test's transaction.
    [Theory]
    [InlineData("MergeInsert")]
    [InlineData("KeyInsert")]
    [InlineData("Upsert")]
    [InlineData("DoNothing")]
    public async Task Spec0090_FR029_AReadBackOfAThousandEntities_IsOneStatementAndCreatesNoTable(string call) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var parents = NewParents(1_000);
        var invoices = NewInvoices(1_000);
        await using var context = fixture.CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var before = await CatalogInsertsAsync(context);

        using var collector = new ActivityCollector("Npgsql");
        long written;
        ActivityTraceId trace;
        using (var root = new Activity($"bulk-readback-fr029-{Run()}").Start()) {
            trace = root.TraceId;
            written = call switch {
                "MergeInsert" => await context.Parents.ExecuteInsertReadBackAsync(parents, Ct),
                "KeyInsert" => await context.Invoices.ExecuteInsertReadBackAsync(invoices, Ct),
                "Upsert" => await context.Invoices.ExecuteUpsertReadBackAsync(invoices, u => u.Match(i => i.Number), Ct),
                _ => await context.Invoices.ExecuteUpsertReadBackAsync(invoices, u => u.Match(i => i.Number).DoNothing(), Ct)
            };
        }

        var after = await CatalogInsertsAsync(context);
        await transaction.CommitAsync(Ct);

        written.Should().Be(1_000);
        collector.Activities.Count(a => a.TraceId == trace).Should().Be(1);
        after.Should().Be(before, "no table is created");
        (call == "MergeInsert" ? parents.Select(p => p.Id > 0) : invoices.Select(i => i.Version != 0))
            .Should().AllBeEquivalentTo(true);
    }

    // Without the context's transaction the arrays run in one of the call's own: Npgsql sends its BEGIN with the
    // statement, and the COMMIT is no traced command, so the call is still one statement. The call opens the
    // connection itself here, and Npgsql traces the opening of a new physical connection as an activity of its own
    // ("CONNECT <database>"); the pool is emptied first so that happens on every run, and only statements count.
    [Fact]
    public async Task Spec0090_FR029_AReadBackWithoutATransaction_IsStillOneStatement() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var parents = NewParents(1_000);
        await using var context = fixture.CreateContext();
        NpgsqlConnection.ClearPool((NpgsqlConnection)context.Database.GetDbConnection());
        using var collector = new ActivityCollector("Npgsql");
        ActivityTraceId trace;
        using (var root = new Activity($"bulk-readback-own-{Run()}").Start()) {
            trace = root.TraceId;
            (await context.Parents.ExecuteInsertReadBackAsync(parents, Ct)).Should().Be(1_000);
        }

        var activities = collector.Activities.Where(a => a.TraceId == trace).ToList();
        activities.Should().Contain(a => a.OperationName.StartsWith("CONNECT ", StringComparison.Ordinal),
            "the emptied pool makes the call open a physical connection");
        activities.Count(a => !a.OperationName.StartsWith("CONNECT ", StringComparison.Ordinal)).Should().Be(1);
        context.Database.CurrentTransaction.Should().BeNull("the call's own transaction is gone with the call");
    }

    private static async Task<long> CatalogInsertsAsync(BulkInsertDbContext context) {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT n_tup_ins FROM pg_stat_xact_sys_tables WHERE relname = 'pg_class'";
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}

/// <summary>
/// Read-back without a database: what it refuses before the connection is used, the version check of the
/// <c>MERGE</c> form (FR-027) as a function of the server's version, and how returned rows are matched and assigned.
/// </summary>
public sealed class BulkReadBackUnitTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 7, 11, 12, 30, 45, TimeSpan.Zero);

    // The returned rows of three parents, in an order of their own: (ordinal, id, token).
    private static (BulkParent[] Parents, BulkReadBackBuffer<BulkParent> Buffer, DataTable Rows) ThreeParents(
        params (object Ordinal, long Id, string? Token)[] rows) {
        using var context = BulkOperationsFixture.CreateOfflineContext();
        var plan = BulkCopyPlan<BulkParent>.Create(context).ReadBack.Value;
        plan.Columns.Select(c => c.DelimitedName).Should()
            .BeEquivalentTo(["\"Id\"", "\"Token\"", "\"NameLength\"", "\"CreatedAt\""], "the key and the generated columns");

        var table = new DataTable();
        table.Columns.Add("ordinal", typeof(long));
        foreach (var column in plan.Columns)
            table.Columns.Add(column.DelimitedName, column.DelimitedName switch {
                "\"Id\"" => typeof(long), "\"Token\"" => typeof(string), "\"NameLength\"" => typeof(int),
                _ => typeof(DateTimeOffset)
            });
        foreach (var (ordinal, id, token) in rows)
            table.Rows.Add([
                ordinal, .. plan.Columns.Select(c => c.DelimitedName switch {
                    "\"Id\"" => id, "\"Token\"" => (object?)token ?? DBNull.Value, "\"NameLength\"" => (int)id, _ => (object)At
                })
            ]);

        BulkParent[] parents = [new() { Name = "a" }, new() { Name = "b" }, new() { Name = "c" }];
        return (parents, new BulkReadBackBuffer<BulkParent>(parents, plan.Columns, "'BulkParent'"), table);
    }

    [Fact]
    public void Spec0090_FR025_ARowIsAssignedToTheInstanceItsOrdinalNames_NotByItsPosition_AndOnlyOnAssign() {
        var (parents, buffer, rows) = ThreeParents((3L, 30, "c"), (1L, 10, "a"), (2L, 20, null));
        using (var reader = rows.CreateDataReader())
            while (reader.Read()) buffer.Read(reader);

        parents.Should().AllSatisfy(p => p.Id.Should().Be(0), "nothing is assigned before the call has succeeded");
        buffer.Rows.Should().Be(3);
        buffer.Assign();
        parents.Select(p => (p.Id, p.Token, p.NameLength, p.CreatedAt))
            .Should().Equal((10, "a", 10, At), (20, null, 20, At), (30, "c", 30, At));
    }

    [Theory]
    [InlineData(2L, "two written rows matched the same instance")]
    [InlineData(null, "a written row matched no instance")]
    [InlineData(4L, "two written rows matched the same instance")]
    public void Spec0090_FR025_ARowThatNamesNoInstanceOrOneAlreadyAssigned_FailsTheCall(long? second, string message) {
        var (parents, buffer, rows) = ThreeParents((2L, 20, "b"), ((object?)second ?? DBNull.Value, 30, "c"));
        using var reader = rows.CreateDataReader();
        reader.Read();
        buffer.Read(reader);
        reader.Read();
        var act = () => buffer.Read(reader);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{message}*No instance was changed*");
        parents.Should().AllSatisfy(p => p.Id.Should().Be(0));
    }

    [Theory]
    [InlineData(16, 4)]
    [InlineData(15, 0)]
    public void Spec0090_FR027_AServerOlderThan17_IsRefused_WithItsVersionTheNeededOneAndTheWayOut(int major, int minor) {
        var act = () => BulkReadBack.EnsureMergeReturning(new Version(major, minor), "BulkParent", ["Id"]);

        act.Should().Throw<NotSupportedException>()
            .WithMessage($"*PostgreSQL 17 or later*({"Id"})*The server is PostgreSQL {major}.{minor}.*" +
                         "Assign the key in the application*or upgrade the server*");
    }

    [Theory]
    [InlineData(17, 0)]
    [InlineData(17, 6)]
    [InlineData(18, 1)]
    public void Spec0090_FR027_PostgreSql17AndLater_AreAccepted(int major, int minor) {
        var act = () => BulkReadBack.EnsureMergeReturning(new Version(major, minor), "BulkParent", ["Id"]);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Spec0090_FR024_AReturnedPropertyWithoutASetter_IsRefusedBeforeTheDatabaseIsTouched() {
        await using var context = new BulkFrozenDbContext();
        BulkFrozenRow[] rows = [new() { Id = Guid.CreateVersion7(), Name = "frozen" }];
        var act = async () => await context.Rows.ExecuteInsertReadBackAsync(rows, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'BulkFrozenRow.Stamp' is read back*'Stamp' has no setter*");
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    // The source rows of a read-back carry the written columns and the position of each row side by side, so a written
    // column of the position's name would be one column twice; the call refuses it before the database is touched.
    [Theory]
    [InlineData("insert")]
    [InlineData("upsert")]
    public async Task Spec0090_FR024_AColumnNamedLikeTheReadBacksOrdinal_IsRefusedBeforeTheDatabaseIsTouched(string call) {
        await using var context = new BulkOrdinalDbContext();
        BulkOrdinalRow[] rows = [new() { Id = Guid.CreateVersion7(), Position = 1 }];
        var act = async () => _ = call == "insert"
            ? await context.Rows.ExecuteInsertReadBackAsync(rows, Ct)
            : await context.Rows.ExecuteUpsertReadBackAsync(rows, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'BulkOrdinalRow.Position' is stored in a column named 'elarion_ordinal'*" +
                         "Map the property to another column name*");
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    [Fact]
    public async Task Spec0090_FR025_AnInstanceWithoutAMatchKey_IsRefusedBeforeTheDatabaseIsTouched() {
        await using var context = BulkOperationsFixture.CreateOfflineContext();
        BulkSubscription[] subscriptions = [
            new() { Id = Guid.CreateVersion7(), Email = "a" }, new() { Id = Guid.CreateVersion7(), Email = null! }
        ];
        var act = async () => await context.Subscriptions.ExecuteUpsertReadBackAsync(subscriptions,
            u => u.Match(s => s.Email), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*matches each written row to its instance on (Email)*position 1 holds null in 'Email'*");
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }
}

/// <summary>A model whose read-back cannot assign a generated column: <see cref="BulkFrozenRow.Stamp"/> has no setter.</summary>
public sealed class BulkFrozenDbContext() : DbContext(new DbContextOptionsBuilder<BulkFrozenDbContext>()
    .UseNpgsql("Host=localhost;Port=1;Database=never-connected;Username=u;Password=p;Timeout=1").Options) {
    public DbSet<BulkFrozenRow> Rows => Set<BulkFrozenRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BulkFrozenRow>(builder => {
            builder.ToTable("bulk_frozen_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Stamp).HasDefaultValueSql("now()");
        });
    }
}

public sealed class BulkFrozenRow {
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public DateTimeOffset Stamp { get; }
}

/// <summary>A model with a column named like the read-back's ordinal: <see cref="BulkOrdinalRow.Position"/>.</summary>
public sealed class BulkOrdinalDbContext() : DbContext(new DbContextOptionsBuilder<BulkOrdinalDbContext>()
    .UseNpgsql("Host=localhost;Port=1;Database=never-connected;Username=u;Password=p;Timeout=1").Options) {
    public DbSet<BulkOrdinalRow> Rows => Set<BulkOrdinalRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BulkOrdinalRow>(builder => {
            builder.ToTable("bulk_ordinal_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).ValueGeneratedNever();
            builder.Property(row => row.Position).HasColumnName("elarion_ordinal");
        });
    }
}

public sealed class BulkOrdinalRow {
    public Guid Id { get; set; }

    public int Position { get; set; }
}
