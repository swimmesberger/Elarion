using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// End-to-end tests for <c>ExecuteInsertAsync</c> (spec 0090): value shapes round-trip, the insert joins the
/// caller's ambient transaction, store-generated columns stay database-filled, a violated constraint fails the
/// call, an empty source sends nothing, and unsupported shapes fail loud before touching the database.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkInsertTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset FixedInstant = new(2026, 7, 11, 12, 30, 45, 123, TimeSpan.Zero);

    private static BulkOrder NewOrder(int index) {
        return new BulkOrder {
            Id = Guid.CreateVersion7(),
            Name = $"order-{index}",
            Description = index % 3 == 0 ? null : $"description {index}",
            Quantity = index,
            Price = 10.25m + index,
            CreatedAt = FixedInstant.AddSeconds(index),
            Active = index % 2 == 0,
            Status = (BulkOrderStatus)(index % 3),
            Rating = index % 4 == 0 ? null : index % 5,
            Tags = index % 5 == 0 ? null : ["bulk", $"t{index}"],
            Payload = index % 6 == 0 ? null : [1, 2, (byte)index]
        };
    }

    // BulkOrder writes an array column (Tags), which arrays cannot carry, so it runs directly and staged.
    [Theory]
    [InlineData("Direct")]
    [InlineData("Staged")]
    public async Task ExecuteInsert_RoundTripsAllValueShapes(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var orders = Enumerable.Range(0, 25).Select(NewOrder).OrderBy(o => o.Id).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Orders.ExecuteInsertAsync(orders, Ct);

        written.Should().Be(orders.Count);
        await using var verify = fixture.CreateContext();
        var read = await verify.Orders.AsNoTracking()
            .Where(o => orders.Select(x => x.Id).Contains(o.Id))
            .OrderBy(o => o.Id)
            .ToListAsync(Ct);
        read.Should().BeEquivalentTo(orders, options => options.WithStrictOrdering());
        context.ChangeTracker.Entries().Should().BeEmpty("bulk insert is non-tracking");
    }

    [Theory]
    [InlineData("Direct")]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task ExecuteInsert_RoundTripsValueShapesWithoutArrayColumns(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var rows = Enumerable.Range(0, 25).Select(NewValueRow).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.ValueRows.ExecuteInsertAsync(rows, Ct);

        written.Should().Be(rows.Count);
        await using var verify = fixture.CreateContext();
        var ids = rows.Select(r => r.Id).ToList();
        var read = await verify.ValueRows.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(Ct);
        read.Should().BeEquivalentTo(rows);
    }

    internal static BulkValueRow NewValueRow(int index) {
        return new BulkValueRow {
            Id = Guid.CreateVersion7(),
            Name = $"row-{index} it's",
            Note = index % 3 == 0 ? null : $"note {index}",
            Quantity = index,
            Big = 10_000_000_000L + index,
            Ratio = index / 4.0,
            Price = 10.25m + index,
            At = FixedInstant.AddSeconds(index),
            Day = new DateOnly(2026, 7, 1).AddDays(index),
            Duration = TimeSpan.FromMinutes(index),
            Active = index % 2 == 0,
            Status = (BulkOrderStatus)(index % 3),
            Stage = index % 4 == 0 ? null : (BulkOrderStatus)(index % 3),
            Rating = index % 4 == 0 ? null : index % 5,
            Payload = index % 6 == 0 ? null : [1, 2, (byte)index],
            Document = index % 5 == 0 ? null : $$"""{"index": {{index}}}""",
            Code = new DeviceCode($"code-{index}"),
            OptionalCode = index % 2 == 0 ? null : new DeviceCode($"optional-{index}")
        };
    }

    [Fact]
    public async Task ExecuteInsert_ManyRows_ReturnsCount() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var orders = Enumerable.Range(0, 10_000).Select(NewOrder).ToList();
        await using var context = fixture.CreateContext();
        var written = await context.Orders.ExecuteInsertAsync(orders, Ct);

        written.Should().Be(10_000);
    }

    [Fact]
    public async Task ExecuteInsert_JoinsAmbientTransaction_RollbackDiscards() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var orders = Enumerable.Range(0, 10).Select(NewOrder).ToList();
        await using var context = fixture.CreateContext();
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct)) {
            await context.Orders.ExecuteInsertAsync(orders, Ct);
            await transaction.RollbackAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Orders.CountAsync(o => orders.Select(x => x.Id).Contains(o.Id), Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ExecuteInsert_JoinsAmbientTransaction_CommitsWithBusinessWrites() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var orders = Enumerable.Range(0, 10).Select(NewOrder).ToList();
        var tracked = NewOrder(999);
        await using var context = fixture.CreateContext();
        await using (var transaction = await context.Database.BeginTransactionAsync(Ct)) {
            context.Orders.Add(tracked);
            await context.SaveChangesAsync(Ct);
            await context.Orders.ExecuteInsertAsync(orders, Ct);
            await transaction.CommitAsync(Ct);
        }

        var expected = orders.Select(o => o.Id).Append(tracked.Id).ToList();
        await using var verify = fixture.CreateContext();
        (await verify.Orders.CountAsync(o => expected.Contains(o.Id), Ct)).Should().Be(expected.Count);
    }

    [Theory]
    [InlineData("Direct")]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task ExecuteInsert_StoreGeneratedColumns_AreFilledByDatabase(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var run = $"m-{mechanism}-{Guid.CreateVersion7():N}-";
        var events = Enumerable.Range(0, 5).Select(i => new BulkAuditEvent { Message = $"{run}{i}" }).ToList();
        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.AuditEvents.ExecuteInsertAsync(events, Ct);

        await using var verify = fixture.CreateContext();
        var read = await verify.AuditEvents.AsNoTracking().Where(e => e.Message.StartsWith(run)).ToListAsync(Ct);
        read.Should().HaveCount(events.Count);
        read.Should().OnlyContain(e => e.Id > 0, "the identity column is database-assigned");
        read.Should().OnlyContain(e => e.RecordedAt > DateTimeOffset.MinValue,
            "the now() default is database-assigned");
    }

    [Fact]
    public async Task ExecuteInsert_StreamsAsyncEnumerable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var ids = new List<Guid>();

        async IAsyncEnumerable<BulkOrder> StreamAsync() {
            for (var i = 0; i < 100; i++) {
                var order = NewOrder(i);
                ids.Add(order.Id);
                yield return order;
                if (i % 25 == 0) await Task.Yield();
            }
        }

        await using var context = fixture.CreateContext();
        var written = await context.Orders.ExecuteInsertAsync(StreamAsync(), Ct);

        written.Should().Be(100);
        await using var verify = fixture.CreateContext();
        (await verify.Orders.CountAsync(o => ids.Contains(o.Id), Ct)).Should().Be(100);
    }

    [Fact]
    public async Task Spec0090_FR007_AnEmptySource_AnswersZeroAndSendsNothing() {
        // The context's host is never reached: any statement sent would fail the call with a connection error.
        await using var context = BulkOperationsFixture.CreateOfflineContext();

        (await context.Orders.ExecuteInsertAsync([], Ct)).Should().Be(0);
        (await context.Orders.ExecuteInsertAsync(Enumerable.Empty<BulkOrder>().Where(_ => true), Ct)).Should().Be(0);
        (await context.Orders.ExecuteInsertAsync(EmptyStreamAsync<BulkOrder>(), Ct)).Should().Be(0);
        (await context.Counters.ExecuteUpsertAsync([], Ct)).Should().Be(0);
        (await context.Counters.ExecuteUpsertAsync(EmptyStreamAsync<BulkCounter>(), Ct)).Should().Be(0);
        (await context.Counters.ExecuteUpsertAsync([], u => u.Match(c => c.Key).DoNothing(), Ct)).Should().Be(0);
        context.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Closed);
    }

    private static async IAsyncEnumerable<T> EmptyStreamAsync<T>() {
        await Task.Yield();
        yield break;
    }

    [Theory]
    [InlineData("Direct")]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task ExecuteInsert_WritesTphDiscriminators(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var dogs = new List<BulkDog> {
            new() { Id = Guid.CreateVersion7(), Name = "rex", FavoriteToy = "ball" },
            new() { Id = Guid.CreateVersion7(), Name = "bello", FavoriteToy = null }
        };
        var cats = new List<BulkCat> { new() { Id = Guid.CreateVersion7(), Name = "mio", Indoor = true } };

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        await context.Set<BulkDog>().ExecuteInsertAsync(dogs, Ct);
        await context.Set<BulkCat>().ExecuteInsertAsync(cats, Ct);

        await using var verify = fixture.CreateContext();
        var ids = dogs.Select(d => d.Id).Concat(cats.Select(c => c.Id)).ToList();
        var readDogs = await verify.Animals.AsNoTracking().OfType<BulkDog>().Where(d => ids.Contains(d.Id))
            .OrderBy(d => d.Name).ToListAsync(Ct);
        var readCats = await verify.Animals.AsNoTracking().OfType<BulkCat>().Where(c => ids.Contains(c.Id))
            .ToListAsync(Ct);
        readDogs.Should().BeEquivalentTo(dogs);
        readCats.Should().BeEquivalentTo(cats);
    }

    [Fact]
    public async Task ExecuteInsert_DerivedInstanceInBaseSet_Throws() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateContext();
        var act = async () => await context.Animals.ExecuteInsertAsync(
            [new BulkDog { Id = Guid.CreateVersion7(), Name = "sneaky", FavoriteToy = "sock" }],
            Ct);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*derived type*");
    }

    [Theory]
    [InlineData("Direct")]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task ExecuteInsert_RoundTripsComplexProperties(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var shipments = Enumerable.Range(0, 20).Select(i => new BulkShipment {
            Id = Guid.CreateVersion7(),
            Reference = $"ship-{i}",
            Address = new ShippingAddress {
                Street = $"Street {i}",
                Note = i % 2 == 0 ? null : $"note {i}",
                Geo = new GeoPoint { Latitude = 47.0 + i, Longitude = 13.0 - i }
            }
        }).ToList();

        await using var context = fixture.CreateContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.Shipments.ExecuteInsertAsync(shipments, Ct);

        written.Should().Be(shipments.Count);
        await using var verify = fixture.CreateContext();
        var read = await verify.Shipments.AsNoTracking()
            .Where(s => shipments.Select(x => x.Id).Contains(s.Id))
            .ToListAsync(Ct);
        read.Should().BeEquivalentTo(shipments);
    }

    // A small list takes the arrays unforced; the direct copy and staging are forced.
    [Theory]
    [InlineData("Direct")]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR012_ARowThatViolatesAUniqueConstraint_FailsTheInsertAndStoresNone(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var key = $"dup-{Guid.CreateVersion7():N}";
        await using var context = fixture.CreateContext();
        await context.Counters.ExecuteInsertAsync([new BulkCounter { Id = Guid.CreateVersion7(), Key = key, Count = 1 }], Ct);

        using var forced = BulkMechanisms.Force(context, mechanism);
        var fresh = new BulkCounter { Id = Guid.CreateVersion7(), Key = $"fresh-{Guid.CreateVersion7():N}", Count = 2 };
        var act = async () => await context.Counters.ExecuteInsertAsync(
            [fresh, new BulkCounter { Id = Guid.CreateVersion7(), Key = key, Count = 3 }], Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        await using var verify = fixture.CreateContext();
        (await verify.Counters.CountAsync(c => c.Id == fresh.Id, Ct)).Should().Be(0, "the insert has no conflict handling");
        (await verify.Counters.SingleAsync(c => c.Key == key, Ct)).Count.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteInsert_FailedCopy_LeavesNoPartialRows() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var duplicate = Guid.CreateVersion7();
        var orders = Enumerable.Range(0, 10).Select(NewOrder).ToList();
        orders[7].Id = orders[2].Id = duplicate;

        await using var context = fixture.CreateContext();
        var act = async () => await context.Orders.ExecuteInsertAsync(orders, Ct);
        await act.Should().ThrowAsync<Exception>("COPY aborts on the primary-key violation");

        await using var verify = fixture.CreateContext();
        (await verify.Orders.CountAsync(o => o.Id == duplicate, Ct)).Should().Be(0, "COPY is all-or-nothing");
    }
}
