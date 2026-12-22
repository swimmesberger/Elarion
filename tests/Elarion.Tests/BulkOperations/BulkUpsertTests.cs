using System.Data;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// <c>ExecuteUpsertAsync</c> (spec 0090): the primary key matches by default, <c>Match</c> names a key or unique
/// index, the default update keeps the stored primary key, <c>DoNothing</c> applies to the match key only, a
/// conflict on another unique index fails the call, and a call is all or nothing with or without a transaction.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkUpsertTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset FixedInstant = new(2026, 7, 11, 12, 30, 45, TimeSpan.Zero);

    private static List<BulkCounter> NewCounters(string prefix, int count) {
        var run = Guid.CreateVersion7().ToString("N");
        return [
            .. Enumerable.Range(0, count)
                .Select(i => new BulkCounter { Id = Guid.CreateVersion7(), Key = $"{prefix}-{run}-{i}", Count = i })
        ];
    }

    private async Task<List<BulkCounter>> StoreCountersAsync(string prefix, int count) {
        var stored = NewCounters(prefix, count);
        await using var context = fixture.CreateContext();
        await context.Counters.ExecuteInsertAsync(stored, Ct);
        return stored;
    }

    [Fact]
    public async Task Spec0090_FR005_FR015_StoredCountersTakeEveryIncomingValue_TheOthersAreInserted() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("all", 5);
        var incoming = stored
            .Select(c => new BulkCounter { Id = c.Id, Key = c.Key + "-renamed", Count = c.Count + 100 })
            .Concat(NewCounters("all-new", 2))
            .ToList();

        await using var context = fixture.CreateContext();
        var written = await context.Counters.ExecuteUpsertAsync(incoming, Ct);

        written.Should().Be(7, "five rows update and two insert");
        await using var verify = fixture.CreateContext();
        var read = await verify.Counters.AsNoTracking()
            .Where(c => incoming.Select(x => x.Id).Contains(c.Id)).ToListAsync(Ct);
        read.Should().BeEquivalentTo(incoming);
        context.ChangeTracker.Entries().Should().BeEmpty("bulk upsert is non-tracking");
    }

    [Fact]
    public async Task Spec0090_FR016_DoNothingByAUniqueName_StoresTheNewOnes_LeavesTheStoredOnes() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("dn", 5);
        var fresh = NewCounters("dn-new", 3);
        var incoming = stored
            .Select(c => new BulkCounter { Id = Guid.CreateVersion7(), Key = c.Key, Count = c.Count + 100 })
            .Concat(fresh)
            .ToList();

        await using var context = fixture.CreateContext();
        var written = await context.Counters.ExecuteUpsertAsync(incoming, u => u.Match(c => c.Key).DoNothing(), Ct);

        written.Should().Be(3, "the answer counts the new rows only");
        await using var verify = fixture.CreateContext();
        var keys = incoming.Select(c => c.Key).ToList();
        var read = await verify.Counters.AsNoTracking().Where(c => keys.Contains(c.Key)).ToListAsync(Ct);
        read.Should().BeEquivalentTo(stored.Concat(fresh), "DoNothing leaves the stored rows as they are");
    }

    [Fact]
    public async Task Spec0090_FR016_DoNothing_AppliesToTheMatchKeyOnly() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        // Matched on the primary key; the row's Key is stored under another id, so the unique index on Key is
        // violated. DoNothing must not swallow that: it is no conflict on the match key.
        var stored = await StoreCountersAsync("dn-pk", 1);
        var fresh = NewCounters("dn-pk-new", 1).Single();

        await using var context = fixture.CreateContext();
        var act = async () => await context.Counters.ExecuteUpsertAsync(
            [fresh, new BulkCounter { Id = Guid.CreateVersion7(), Key = stored[0].Key, Count = 9 }],
            u => u.DoNothing(), Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        await using var verify = fixture.CreateContext();
        (await verify.Counters.CountAsync(c => c.Id == fresh.Id, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0090_FR013_SC006_AnUpsertByAUniqueIndex_KeepsTheStoredPrimaryKey() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var device = $"device-{Guid.CreateVersion7():N}";
        var stored = Enumerable.Range(0, 3).Select(i => new BulkReading {
            Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(i), Value = i,
            ReceivedAt = FixedInstant
        }).ToList();
        await using (var seed = fixture.CreateContext()) await seed.Readings.ExecuteInsertAsync(stored, Ct);

        var incoming = stored
            .Select(r => new BulkReading {
                Id = Guid.CreateVersion7(), DeviceId = r.DeviceId, At = r.At, Value = r.Value + 0.5,
                ReceivedAt = FixedInstant.AddHours(1)
            })
            .Append(new BulkReading {
                Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(10), Value = 10,
                ReceivedAt = FixedInstant.AddHours(1)
            })
            .ToList();

        await using var context = fixture.CreateContext();
        var written = await context.Readings.ExecuteUpsertAsync(incoming, u => u.Match(r => new { r.DeviceId, r.At }), Ct);

        written.Should().Be(4);
        await using var verify = fixture.CreateContext();
        var read = await verify.Readings.AsNoTracking().Where(r => r.DeviceId == device).OrderBy(r => r.At)
            .ToListAsync(Ct);
        read.Select(r => r.Id).Should().Equal(stored.Select(r => r.Id).Append(incoming[^1].Id),
            "an upsert never changes the primary key of a stored row");
        read.Select(r => r.Value).Should().Equal(0.5, 1.5, 2.5, 10);
        read.Should().OnlyContain(r => r.ReceivedAt == FixedInstant.AddHours(1));
    }

    [Fact]
    public async Task Spec0090_FR012_AConflictOnAnotherUniqueIndexThanTheMatchKey_FailsAndStoresNothing() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("other", 1);
        var fresh = NewCounters("other-new", 1).Single();
        var update = new BulkCounter { Id = stored[0].Id, Key = stored[0].Key, Count = 77 };

        await using var context = fixture.CreateContext();
        var act = async () => await context.Counters.ExecuteUpsertAsync(
            [update, fresh, new BulkCounter { Id = Guid.CreateVersion7(), Key = stored[0].Key, Count = 9 }], Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        await using var verify = fixture.CreateContext();
        (await verify.Counters.CountAsync(c => c.Id == fresh.Id, Ct)).Should().Be(0);
        (await verify.Counters.SingleAsync(c => c.Id == stored[0].Id, Ct)).Count.Should().Be(0);
    }

    [Fact]
    public async Task Spec0090_FR013_AMatchKeyThatIsNoKeyOrUniqueIndex_FailsBeforeTheConnectionIsUsed() {
        // The context's host is never reached, so a failure after the connection was used would be a connection error.
        await using var context = BulkOperationsFixture.CreateOfflineContext();
        BulkCounter[] counters = [new() { Id = Guid.CreateVersion7(), Key = "k", Count = 1 }];

        var notUnique = async () => await context.Counters.ExecuteUpsertAsync(counters, u => u.Match(c => c.Count), Ct);
        var notAProperty = async () =>
            await context.Counters.ExecuteUpsertAsync(counters, u => u.Match(c => c.Key.Length), Ct);
        var twice = async () =>
            await context.Counters.ExecuteUpsertAsync(counters, u => u.Match(c => c.Key).Match(c => c.Id), Ct);

        await notUnique.Should().ThrowAsync<InvalidOperationException>().WithMessage("*(Count)*no key or unique index*");
        await notAProperty.Should().ThrowAsync<InvalidOperationException>().WithMessage("*c.Key.Length*Match*");
        await twice.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Match is called 2 times*");
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    [Fact]
    public async Task Spec0090_FR013_AMatchOnTheAlternateKeyOfTheModel_IsAccepted() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("alt", 1);

        await using var context = fixture.CreateContext();
        var written = await context.Counters.ExecuteUpsertAsync(
            [new BulkCounter { Id = Guid.CreateVersion7(), Key = stored[0].Key, Count = 42 }],
            u => u.Match(c => c.Key), Ct);

        written.Should().Be(1);
        await using var verify = fixture.CreateContext();
        var read = await verify.Counters.AsNoTracking().SingleAsync(c => c.Key == stored[0].Key, Ct);
        read.Count.Should().Be(42);
        read.Id.Should().Be(stored[0].Id, "the stored row keeps its primary key");
    }

    [Fact]
    public async Task Spec0090_FR010_AnUpsertWritesAStreamAsItIsProduced() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("stream", 10);
        var produced = 0;

        async IAsyncEnumerable<BulkCounter> StreamAsync() {
            foreach (var counter in stored) {
                produced++;
                yield return new BulkCounter { Id = counter.Id, Key = counter.Key, Count = counter.Count + 1 };
                await Task.Yield();
            }

            foreach (var counter in NewCounters("stream-new", 5)) {
                produced++;
                yield return counter;
            }
        }

        await using var context = fixture.CreateContext();
        var written = await context.Counters.ExecuteUpsertAsync(StreamAsync(), Ct);

        written.Should().Be(15);
        produced.Should().Be(15);
        await using var verify = fixture.CreateContext();
        var ids = stored.Select(c => c.Id).ToList();
        (await verify.Counters.Where(c => ids.Contains(c.Id)).SumAsync(c => c.Count, Ct))
            .Should().Be(stored.Sum(c => c.Count + 1));
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR009_AnUpsertWithoutATransactionThatFails_StoresNothingAndLeavesNothing(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("atomic", 1);
        var fresh = NewCounters("atomic-new", 3);

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        // Held open so the check below sees the session the call ran on, temporary tables included.
        await context.Database.OpenConnectionAsync(Ct);
        var act = async () => await context.Counters.ExecuteUpsertAsync(
            [.. fresh, new BulkCounter { Id = Guid.CreateVersion7(), Key = stored[0].Key, Count = 9 }], Ct);

        await act.Should().ThrowAsync<PostgresException>();
        (await CountTemporaryTablesAsync(context)).Should().Be(0, "the call's own transaction took its staging table");
        await using var verify = fixture.CreateContext();
        var ids = fresh.Select(c => c.Id).ToList();
        (await verify.Counters.CountAsync(c => ids.Contains(c.Id), Ct)).Should().Be(0, "the upsert is all or nothing");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR009_AnUpsertInTheContextsTransaction_LeavesNoStagingTableInIt(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await context.Counters.ExecuteUpsertAsync(NewCounters("in-tx", 3), Ct);

        (await CountTemporaryTablesAsync(context)).Should().Be(0, "the staging table is dropped before the commit");
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task ExecuteUpsert_JoinsAmbientTransaction_RollbackDiscards() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("tx", 1);
        await using var context = fixture.CreateContext();
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct)) {
            await context.Counters.ExecuteUpsertAsync(
                [new BulkCounter { Id = stored[0].Id, Key = stored[0].Key, Count = 99 }], Ct);
            await transaction.RollbackAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Counters.AsNoTracking().SingleAsync(c => c.Id == stored[0].Id, Ct)).Count.Should().Be(0);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_SetProperties_ChangesOnlyTheNamedColumns(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var (stored, incoming) = await StoreReadingsAsync();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Readings.ExecuteUpsertAsync(incoming,
            u => u.Match(r => new { r.DeviceId, r.At }).SetProperties(r => r.Value), Ct);

        written.Should().Be(3);
        var read = await ReadReadingsAsync(stored[0].DeviceId);
        read.Select(r => r.Value).Should().Equal(0.5, 1.5, 2.5);
        read.Should().OnlyContain(r => r.ReceivedAt == FixedInstant, "ReceivedAt is not named");
        read.Select(r => r.Id).Should().Equal(stored.Select(r => r.Id));
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_SetPropertiesWithAnAnonymousType_ChangesBothColumns(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var (stored, incoming) = await StoreReadingsAsync();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Readings.ExecuteUpsertAsync(incoming,
            u => u.Match(r => new { r.DeviceId, r.At }).SetProperties(r => new { r.Value, r.ReceivedAt }), Ct);

        var read = await ReadReadingsAsync(stored[0].DeviceId);
        read.Select(r => r.Value).Should().Equal(0.5, 1.5, 2.5);
        read.Should().OnlyContain(r => r.ReceivedAt == FixedInstant.AddHours(1));
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_SetAllExcept_TakesEveryIncomingValueButTheNamedOnes(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreSubscriptionsAsync(3);
        var incoming = stored.Select(s => new BulkSubscription {
            Id = s.Id, Email = s.Email, Plan = "pro", Seats = s.Seats + 10
        }).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Subscriptions.ExecuteUpsertAsync(incoming, u => u.SetAllExcept(s => s.Plan), Ct);

        var read = await ReadSubscriptionsAsync(stored);
        read.Select(s => s.Seats).Should().Equal(stored.Select(s => s.Seats + 10));
        read.Should().OnlyContain(s => s.Plan == "basic", "Plan is excepted");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_OnlySetPropertyCalls_AssignExactlyTheirConstants(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("const", 3);
        var fresh = NewCounters("const-new", 2);
        var incoming = stored
            .Select(c => new BulkCounter { Id = c.Id, Key = c.Key + "-renamed", Count = 100 })
            .Concat(fresh)
            .ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Counters.ExecuteUpsertAsync(incoming, u => u.SetProperty(c => c.Count, -7), Ct);

        written.Should().Be(5);
        await using var verify = fixture.CreateContext();
        var ids = incoming.Select(c => c.Id).ToList();
        var read = await verify.Counters.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(Ct);
        read.Where(c => stored.Any(s => s.Id == c.Id)).Should().BeEquivalentTo(
            stored.Select(c => new BulkCounter { Id = c.Id, Key = c.Key, Count = -7 }),
            "a stored row takes the constant and keeps its Key");
        read.Where(c => fresh.Any(f => f.Id == c.Id)).Should().BeEquivalentTo(fresh, "a new row is inserted as given");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_SetAllExceptFollowedBySetProperty_TheConstantWinsForItsColumn(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreSubscriptionsAsync(2);
        var incoming = stored.Select(s => new BulkSubscription {
            Id = s.Id, Email = s.Email, Plan = "pro", Seats = 5
        }).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Subscriptions.ExecuteUpsertAsync(incoming,
            u => u.SetAllExcept(s => s.Seats).SetProperty(s => s.Seats, 99).SetProperty(s => s.Plan, "it's enterprise"),
            Ct);

        var read = await ReadSubscriptionsAsync(stored);
        read.Should().OnlyContain(s => s.Seats == 99 && s.Plan == "it's enterprise");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR020_AConstantGoesThroughTheValueConverterAsAParameter(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = Enumerable.Range(0, 4).Select(BulkInsertTests.NewValueRow).ToList();
        await using (var seed = fixture.CreateContext()) await seed.ValueRows.ExecuteInsertAsync(stored, Ct);

        var incoming = stored.Select(r => {
            var next = BulkInsertTests.NewValueRow(r.Quantity + 10);
            next.Id = r.Id;
            return next;
        }).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.ValueRows.ExecuteUpsertAsync(incoming, u => u
            .SetAllExcept(r => r.Note)
            .SetProperty(r => r.Code, new DeviceCode("const'; DROP TABLE bulk_value_rows; --"))
            .SetProperty(r => r.Status, BulkOrderStatus.Shipped)
            .SetProperty(r => r.OptionalCode, null), Ct);

        await using var verify = fixture.CreateContext();
        var ids = stored.Select(r => r.Id).ToList();
        var read = await verify.ValueRows.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(Ct);
        read.Should().BeEquivalentTo(incoming.Select((r, i) => new BulkValueRow {
            Id = r.Id, Name = r.Name, Note = stored[i].Note, Quantity = r.Quantity, Big = r.Big, Ratio = r.Ratio,
            Price = r.Price, At = r.At, Day = r.Day, Duration = r.Duration, Active = r.Active,
            Status = BulkOrderStatus.Shipped, Stage = r.Stage, Rating = r.Rating, Payload = r.Payload,
            Document = r.Document, Code = new DeviceCode("const'; DROP TABLE bulk_value_rows; --"), OptionalCode = null
        }));
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR014_AFilteredUniqueIndex_MatchesLiveRowsAndInsertsBesideArchivedOnes(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = Guid.CreateVersion7().ToString("N");
        var live = new BulkSubscription { Id = Guid.CreateVersion7(), Email = $"live-{run}", Plan = "basic", Seats = 1 };
        var archived = new BulkSubscription {
            Id = Guid.CreateVersion7(), Email = $"archived-{run}", Plan = "basic", Seats = 1,
            ArchivedAt = FixedInstant
        };
        await using (var seed = fixture.CreateContext())
            await seed.Subscriptions.ExecuteInsertAsync([live, archived], Ct);

        var incoming = new[] { live.Email, archived.Email }
            .Select(email => new BulkSubscription { Id = Guid.CreateVersion7(), Email = email, Plan = "pro", Seats = 9 })
            .ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Subscriptions.ExecuteUpsertAsync(incoming, u => u.Match(s => s.Email), Ct);

        written.Should().Be(2);
        await using var verify = fixture.CreateContext();
        var read = await verify.Subscriptions.AsNoTracking()
            .Where(s => s.Email == live.Email || s.Email == archived.Email).ToListAsync(Ct);
        read.Should().HaveCount(3, "the live row is updated, and a live row is inserted beside the archived one");
        read.Single(s => s.Email == live.Email).Should().Match<BulkSubscription>(s =>
            s.Id == live.Id && s.Plan == "pro" && s.Seats == 9);
        read.Single(s => s.Id == archived.Id).Should().Match<BulkSubscription>(s =>
            s.Plan == "basic" && s.ArchivedAt == FixedInstant, "the archived row is not covered by the index");
        read.Single(s => s.Email == archived.Email && s.ArchivedAt == null).Id.Should().Be(incoming[1].Id);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR022_ASourceThatHoldsAKeyTwice_FailsWithAMessageThatSaysSo_AndStoresNothing(
        string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("twice", 1);
        var fresh = NewCounters("twice-new", 2);
        List<BulkCounter> incoming = [
            .. fresh,
            new() { Id = stored[0].Id, Key = stored[0].Key, Count = 1 },
            new() { Id = stored[0].Id, Key = stored[0].Key, Count = 2 }
        ];

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.Counters.ExecuteUpsertAsync(incoming, Ct);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*holds a match key (Id) twice*");
        thrown.Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.CardinalityViolation);
        await using var verify = fixture.CreateContext();
        var ids = fresh.Select(c => c.Id).ToList();
        (await verify.Counters.CountAsync(c => ids.Contains(c.Id), Ct)).Should().Be(0);
        (await verify.Counters.SingleAsync(c => c.Id == stored[0].Id, Ct)).Count.Should().Be(0);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR022_WithDoNothing_AKeyTwiceIsNoError(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var fresh = NewCounters("twice-dn", 1).Single();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Counters.ExecuteUpsertAsync(
            [fresh, new BulkCounter { Id = Guid.CreateVersion7(), Key = fresh.Key, Count = 5 }],
            u => u.Match(c => c.Key).DoNothing(), Ct);

        written.Should().Be(1, "PostgreSQL skips the second row of a key DO NOTHING has seen");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_TheSumOfStoredAndIncomingHits_GrowsTheStoredCounter_AndNothingElseOfItChanges(
        string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("sum", 3);
        var fresh = NewCounters("sum-new", 2);
        var incoming = stored
            .Select(c => new BulkCounter { Id = c.Id, Key = c.Key + "-renamed", Count = 10 })
            .Concat(fresh)
            .ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Counters.ExecuteUpsertAsync(incoming,
            u => u.SetProperty(c => c.Count, (stored, incoming) => stored.Count + incoming.Count), Ct);

        written.Should().Be(5);
        await using var verify = fixture.CreateContext();
        var ids = incoming.Select(c => c.Id).ToList();
        var read = await verify.Counters.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(Ct);
        read.Where(c => stored.Any(s => s.Id == c.Id)).Should().BeEquivalentTo(
            stored.Select(c => new BulkCounter { Id = c.Id, Key = c.Key, Count = c.Count + 10 }),
            "the hits grow by the incoming hits, and the Key stays as stored");
        read.Where(c => fresh.Any(f => f.Id == c.Id)).Should().BeEquivalentTo(fresh, "a new row is inserted as given");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_AConstantSetter_EveryUpdatedRowHoldsTheValue(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreSubscriptionsAsync(3);
        var incoming = stored.Select(s => new BulkSubscription { Id = s.Id, Email = s.Email, Plan = "pro", Seats = 1 })
            .ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Subscriptions.ExecuteUpsertAsync(incoming, u => u.SetProperty(s => s.Plan, "import"), Ct);

        var read = await ReadSubscriptionsAsync(stored);
        read.Should().OnlyContain(s => s.Plan == "import");
        read.Select(s => s.Seats).Should().Equal(stored.Select(s => s.Seats), "only the set column changes");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR017_SetAllExceptFollowedByTheSum_TakesEveryIncomingValueButTheExcepted_AndTheSum(
        string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = UpsertExpressionTests.StoredScore();
        await using (var seed = fixture.CreateContext()) await seed.Scores.ExecuteInsertAsync([stored], Ct);
        var incoming = UpsertExpressionTests.IncomingScore(stored);
        incoming.Label = "incoming";

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Scores.ExecuteUpsertAsync([incoming], u => u
            .SetAllExcept(s => s.CreatedAt)
            .SetProperty(s => s.Hits, (stored, incoming) => stored.Hits + incoming.Hits), Ct);

        await using var verify = fixture.CreateContext();
        var read = await verify.Scores.AsNoTracking().SingleAsync(s => s.Id == stored.Id, Ct);
        read.Should().BeEquivalentTo(incoming, options => options
            .Excluding(s => s.CreatedAt).Excluding(s => s.Hits).Excluding(s => s.Stamp));
        read.CreatedAt.Should().Be(stored.CreatedAt, "CreatedAt is excepted");
        read.Hits.Should().Be(stored.Hits + incoming.Hits);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR018_AConditionTurnsAnOlderReadingDown_Unchanged_NotInserted_NotCounted(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var (stored, _) = await StoreReadingsAsync();
        var device = stored[0].DeviceId;
        List<BulkReading> incoming = [
            new() {
                Id = Guid.CreateVersion7(), DeviceId = device, At = stored[0].At, Value = 100,
                ReceivedAt = FixedInstant.AddHours(1)
            },
            new() {
                Id = Guid.CreateVersion7(), DeviceId = device, At = stored[1].At, Value = 200,
                ReceivedAt = FixedInstant.AddHours(-1)
            },
            new() {
                Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(30), Value = 300,
                ReceivedAt = FixedInstant
            }
        ];

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Readings.ExecuteUpsertAsync(incoming, u => u
            .Match(r => new { r.DeviceId, r.At })
            .Where((stored, incoming) => incoming.ReceivedAt > stored.ReceivedAt), Ct);

        written.Should().Be(2, "the newer reading updates, the new one inserts, the older one is not counted");
        var read = await ReadReadingsAsync(device);
        read.Should().HaveCount(4, "the older reading is not inserted");
        read.Single(r => r.Id == stored[0].Id).Value.Should().Be(100);
        read.Single(r => r.Id == stored[1].Id).Should().BeEquivalentTo(stored[1], "the older reading leaves it unchanged");
        read.Single(r => r.At == FixedInstant.AddMinutes(30)).Id.Should().Be(incoming[2].Id);
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR018_WhereWithNoColumnNamed_GatesTheDefaultUpdate(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = await StoreCountersAsync("gate", 2);
        List<BulkCounter> incoming = [
            new() { Id = stored[0].Id, Key = stored[0].Key + "-up", Count = stored[0].Count + 5 },
            new() { Id = stored[1].Id, Key = stored[1].Key + "-down", Count = stored[1].Count - 5 }
        ];

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Counters.ExecuteUpsertAsync(incoming,
            u => u.Where((stored, incoming) => incoming.Count > stored.Count), Ct);

        written.Should().Be(1);
        await using var verify = fixture.CreateContext();
        var ids = stored.Select(c => c.Id).ToList();
        var read = await verify.Counters.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(Ct);
        read.Should().BeEquivalentTo([incoming[0], stored[1]], "the row that passes takes every incoming value");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR014_FR018_AConditionOnTheStoredRow_StillMatchesAFilteredUniqueIndex(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        // The condition names the stored row by the table's own name; the index filter, which the conflict target
        // repeats, has to keep applying to the same table.
        var stored = await StoreSubscriptionsAsync(2);
        var incoming = stored
            .Select(s => new BulkSubscription { Id = Guid.CreateVersion7(), Email = s.Email, Plan = "pro", Seats = 1 })
            .ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Subscriptions.ExecuteUpsertAsync(incoming, u => u
            .Match(s => s.Email)
            .Where((stored, incoming) => incoming.Seats > stored.Seats && stored.ArchivedAt == null), Ct);

        written.Should().Be(1, "only the row with fewer seats than the incoming one is updated");
        var read = await ReadSubscriptionsAsync(stored);
        read.Select(s => s.Plan).Should().Equal("pro", "basic");
        await using var verify = fixture.CreateContext();
        var emails = stored.Select(s => s.Email).ToList();
        (await verify.Subscriptions.CountAsync(s => emails.Contains(s.Email), Ct)).Should().Be(2, "nothing is inserted");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_TwoNullablePropertiesThatAreBothNull_CountAsEqual(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var bothNull = UpsertExpressionTests.StoredScore();
        var oneNull = UpsertExpressionTests.StoredScore();
        await using (var seed = fixture.CreateContext()) await seed.Scores.ExecuteInsertAsync([bothNull, oneNull], Ct);
        var incomingBothNull = UpsertExpressionTests.IncomingScore(bothNull);
        incomingBothNull.Best = null;
        var incomingOneNull = UpsertExpressionTests.IncomingScore(oneNull);

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Scores.ExecuteUpsertAsync([incomingBothNull, incomingOneNull], u => u
            .SetProperty(s => s.Result, 1)
            .Where((stored, incoming) => stored.Best == incoming.Best), Ct);

        written.Should().Be(1);
        await using var verify = fixture.CreateContext();
        (await verify.Scores.AsNoTracking().SingleAsync(s => s.Id == bothNull.Id, Ct)).Result.Should()
            .Be(1, "null == null is true");
        (await verify.Scores.AsNoTracking().SingleAsync(s => s.Id == oneNull.Id, Ct)).Result.Should()
            .BeNull("null == 5 is false");
    }

    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR019_AMemberOfAComplexPropertyInAValue(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = new BulkShipment {
            Id = Guid.CreateVersion7(), Reference = "ref",
            Address = new ShippingAddress { Street = "s", Geo = new GeoPoint { Latitude = 10, Longitude = 20 } }
        };
        await using (var seed = fixture.CreateContext()) await seed.Shipments.ExecuteInsertAsync([stored], Ct);
        var incoming = new BulkShipment {
            Id = stored.Id, Reference = "ref",
            Address = new ShippingAddress { Street = "t", Geo = new GeoPoint { Latitude = 1.5, Longitude = 2 } }
        };

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Shipments.ExecuteUpsertAsync([incoming], u => u
            .SetProperty(s => s.Address.Geo.Latitude,
                (stored, incoming) => stored.Address.Geo.Latitude + incoming.Address.Geo.Latitude)
            .Where((stored, incoming) => stored.Address.Street != incoming.Address.Street), Ct);

        await using var verify = fixture.CreateContext();
        var read = await verify.Shipments.AsNoTracking().SingleAsync(s => s.Id == stored.Id, Ct);
        read.Address.Geo.Latitude.Should().Be(11.5);
        read.Address.Geo.Longitude.Should().Be(20, "only the set member changes");
        read.Address.Street.Should().Be("s");
    }

    [Fact]
    public async Task Spec0090_FR030_ACancelledUpsertWithoutATransaction_LeavesNoTemporaryObject() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateContext();
        await context.Database.OpenConnectionAsync(Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var act = async () => await context.Counters.ExecuteUpsertAsync(
            CancelledStreamAsync(cancellation, NewCounters("cancel", 50)), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await CountTemporaryTablesAsync(context)).Should().Be(0, "the call's own transaction is rolled back");
        await using var verify = fixture.CreateContext();
        (await verify.Counters.CountAsync(c => c.Key.StartsWith("cancel-"), Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0090_FR030_ACancelledUpsertInTheContextsTransaction_LeavesNoTemporaryObject() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateContext();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct)) {
            var act = async () => await context.Counters.ExecuteUpsertAsync(
                CancelledStreamAsync(cancellation, NewCounters("cancel-tx", 50)), cancellation.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            await transaction.RollbackAsync(Ct);
        }

        // The rollback takes what the call created in the caller's transaction; the session holds nothing more.
        await context.Database.OpenConnectionAsync(Ct);
        (await CountTemporaryTablesAsync(context)).Should().Be(0);
    }

    // Yields half of the rows, cancels, and observes the cancellation as a stream that honours its token does.
    private static async IAsyncEnumerable<BulkCounter> CancelledStreamAsync(
        CancellationTokenSource cancellation,
        IReadOnlyList<BulkCounter> rows) {
        for (var i = 0; i < rows.Count; i++) {
            if (i == rows.Count / 2) await cancellation.CancelAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            yield return rows[i];
            await Task.Yield();
        }
    }

    private async Task<(List<BulkReading> Stored, List<BulkReading> Incoming)> StoreReadingsAsync() {
        var device = $"device-{Guid.CreateVersion7():N}";
        var stored = Enumerable.Range(0, 3).Select(i => new BulkReading {
            Id = Guid.CreateVersion7(), DeviceId = device, At = FixedInstant.AddMinutes(i), Value = i,
            ReceivedAt = FixedInstant
        }).ToList();
        await using (var seed = fixture.CreateContext()) await seed.Readings.ExecuteInsertAsync(stored, Ct);

        var incoming = stored.Select(r => new BulkReading {
            Id = Guid.CreateVersion7(), DeviceId = r.DeviceId, At = r.At, Value = r.Value + 0.5,
            ReceivedAt = FixedInstant.AddHours(1)
        }).ToList();
        return (stored, incoming);
    }

    private async Task<List<BulkReading>> ReadReadingsAsync(string device) {
        await using var verify = fixture.CreateContext();
        return await verify.Readings.AsNoTracking().Where(r => r.DeviceId == device).OrderBy(r => r.At).ToListAsync(Ct);
    }

    private async Task<List<BulkSubscription>> StoreSubscriptionsAsync(int count) {
        var run = Guid.CreateVersion7().ToString("N");
        var stored = Enumerable.Range(0, count).Select(i => new BulkSubscription {
            Id = Guid.CreateVersion7(), Email = $"s{i}-{run}", Plan = "basic", Seats = i
        }).ToList();
        await using var seed = fixture.CreateContext();
        await seed.Subscriptions.ExecuteInsertAsync(stored, Ct);
        return stored;
    }

    private async Task<List<BulkSubscription>> ReadSubscriptionsAsync(IEnumerable<BulkSubscription> rows) {
        var ids = rows.Select(s => s.Id).ToList();
        await using var verify = fixture.CreateContext();
        return [.. (await verify.Subscriptions.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(Ct))
            .OrderBy(s => ids.IndexOf(s.Id))];
    }

    private static async Task<long> CountTemporaryTablesAsync(BulkInsertDbContext context) {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_class WHERE relnamespace = pg_my_temp_schema()";
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
