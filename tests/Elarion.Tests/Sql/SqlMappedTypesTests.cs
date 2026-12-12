using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0017 (mapped types on the SQL tier) that both databases run, through the
/// generated mappers and key statements and through hand-written statements. A derived class supplies the database;
/// the types only PostgreSQL has are tested in the PostgreSQL class.
/// </summary>
public abstract class SqlMappedTypesTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected SqlMappedTypesTests() {
        SqlMappedTypesJson.Install();
    }

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    protected static TypedOrder FullOrder() {
        return new TypedOrder {
            Id = TypedOrderId.New(),
            Customer = new CustomerCode("C-100"),
            ReferredBy = new CustomerCode("C-007"),
            Status = TypedOrderStatus.Shipped,
            PreviousStatus = TypedOrderStatus.Open,
            Flags = TypedOrderFlags.Gift | TypedOrderFlags.Express,
            Priority = TypedPriority.High,
            Escalation = TypedPriority.Low,
            Code = 1234,
            Total = new Money(120.50m, "EUR"),
            Discount = new Money(10.25m, "EUR"),
            ShipTo = new TypedAddress { Street = "Main Street 1", City = "Linz", Zip = "4020" },
            DueOn = new DateOnly(2026, 7, 1),
            DeliveredOn = new DateOnly(2026, 7, 3),
            CutOff = new TimeOnly(16, 30),
            PickedAt = new TimeOnly(9, 15, 30),
            PlacedAt = new DateTimeOffset(2026, 6, 30, 8, 0, 0, TimeSpan.Zero),
            PaidAt = new DateTimeOffset(2026, 6, 30, 8, 5, 0, TimeSpan.Zero),
            Note = new TypedOrderNote { Text = "leave at the door", Priority = 2 },
            Version = 1
        };
    }

    protected static TypedOrder SparseOrder() {
        return new TypedOrder {
            Id = TypedOrderId.New(),
            Customer = new CustomerCode("C-200"),
            Status = TypedOrderStatus.Open,
            Total = new Money(0m, "USD"),
            DueOn = new DateOnly(2026, 1, 31),
            CutOff = TimeOnly.MinValue,
            PlacedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Version = 1
        };
    }

    private async Task<TypedOrder> StoreAsync(TypedOrder order) {
        await using var session = NewSession();
        return await session.InsertAsync(order, Ct);
    }

    private async Task<TypedOrder?> LoadAsync(TypedOrderId id) {
        await using var session = NewSession();
        return await session.FindAsync(TypedOrder.ByKey(id), Ct);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The tests pass the column names.")]
    private async Task<T?> ColumnAsync<T>(string column, TypedOrderId id) {
        await using var session = NewSession();
        return await session.QueryValueOrDefaultAsync<T>(
            new SqlStatement($"SELECT {SqlStatement.Verbatim(column)} FROM typed_orders WHERE id = {id}"), Ct);
    }

    // ---- Every type both databases have, through the generated mapper and key statements ------------------

    [Fact]
    public async Task InsertAndFind_EveryMappedType_RoundTrips() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());

        var found = await LoadAsync(order.Id);

        found.Should().Be(FullOrder() with { Id = order.Id });
    }

    [Fact]
    public async Task InsertAndFind_NullVariants_RoundTripAsNull() {
        SkipUnlessAvailable();
        var order = await StoreAsync(SparseOrder());

        var found = await LoadAsync(order.Id);

        found.Should().Be(order);
        found!.ReferredBy.Should().BeNull();
        found.PreviousStatus.Should().BeNull();
        found.Discount.Should().BeNull();
        found.ShipTo.Should().BeNull();
        found.Note.Should().BeNull();
        (await ColumnAsync<string>("ship_street", order.Id)).Should().BeNull();
    }

    [Fact]
    public async Task CopyIn_EveryMappedTypeAndTheirNullVariants_RoundTrip() {
        // Spec 0040, FR-008 to FR-010: binary COPY on PostgreSQL, the batched insert on SQLite, the same call on both.
        SkipUnlessAvailable();
        TypedOrder[] orders = [FullOrder(), SparseOrder()];
        await using (var session = NewSession()) {
            (await session.CopyInAsync(orders, Ct)).Should().Be(2);
        }

        (await LoadAsync(orders[0].Id)).Should().Be(orders[0]);
        (await LoadAsync(orders[1].Id)).Should().Be(orders[1]);
        (await ColumnAsync<string>("status", orders[0].Id)).Should().Be("Shipped");
        (await ColumnAsync<string>("code", orders[0].Id)).Should().Be("4321");
    }

    [Fact]
    public async Task InsertMany_EveryMappedTypeAndTheirNullVariants_RoundTrip() {
        // ADR-0179: one statement over one array per column on PostgreSQL, one insert per row on SQLite.
        SkipUnlessAvailable();
        TypedOrder[] orders = [FullOrder(), SparseOrder()];
        await using (var session = NewSession()) {
            (await session.InsertManyAsync(orders, cancellationToken: Ct)).Should().Be(2);
        }

        (await LoadAsync(orders[0].Id)).Should().Be(orders[0]);
        (await LoadAsync(orders[1].Id)).Should().Be(orders[1]);
        (await ColumnAsync<string>("status", orders[0].Id)).Should().Be("Shipped");
        (await ColumnAsync<string>("code", orders[0].Id)).Should().Be("4321");
        (await ColumnAsync<string>("ship_street", orders[1].Id)).Should().BeNull();
    }

    [Fact]
    public async Task ManyByKeys_AKeyWithAConverter_ConvertsTheValuesTheKeysHold() {
        // ADR-0179: the values of a converted key are converted into one array of provider values.
        SkipUnlessAvailable();
        var full = await StoreAsync(FullOrder());
        var sparse = await StoreAsync(SparseOrder());
        List<TypedOrderId> ids = [full.Id, sparse.Id, TypedOrderId.New()];
        await using var session = NewSession();

        (await session.FindManyAsync(TypedOrder.ByKeys(ids), Ct)).Should().HaveCount(2);
        (await session.DeleteManyAsync(TypedOrder.ByKeys(ids), Ct)).Should().Be(2);
        (await LoadAsync(full.Id)).Should().BeNull();
    }

    [Fact]
    public async Task UpdateManyRows_EveryMappedTypeAndTheirNullVariants_RoundTrip() {
        // Spec 0040, FR-012 and FR-013: one statement over one array per column on PostgreSQL, a row at a time on SQLite.
        SkipUnlessAvailable();
        var full = await StoreAsync(FullOrder());
        var sparse = await StoreAsync(SparseOrder());
        var changedFull = SparseOrder() with { Id = full.Id, Version = full.Version };
        var changedSparse = FullOrder() with { Id = sparse.Id, Version = sparse.Version };
        await using var session = NewSession();

        var updated = await session.UpdateManyAsync([changedFull, changedSparse], Ct);

        updated.IsSuccess.Should().BeTrue();
        updated.Value.Should().Equal(changedFull with { Version = 2 }, changedSparse with { Version = 2 });
        (await LoadAsync(full.Id)).Should().Be(changedFull with { Version = 2 });
        (await LoadAsync(sparse.Id)).Should().Be(changedSparse with { Version = 2 });
    }

    [Fact]
    public async Task Columns_StoreEnumsByNameOrNumber_AndConvertedValuesAsTheirProviderValue() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder() with { Status = TypedOrderStatus.Canceled });

        (await ColumnAsync<string>("status", order.Id)).Should().Be("Cancelled", "an alias writes the first name of its value");
        (await ColumnAsync<string>("previous_status", order.Id)).Should().Be("Open");
        (await ColumnAsync<int>("flags", order.Id)).Should().Be(3, "a [Flags] enum is stored as its number");
        (await ColumnAsync<int>("priority", order.Id)).Should().Be(2, "its type declares a number");
        (await ColumnAsync<string>("escalation", order.Id)).Should().Be("Low", "the property declares text");
        (await ColumnAsync<string>("code", order.Id)).Should().Be("4321", "the property's converter reverses the digits");
        (await ColumnAsync<string>("customer", order.Id)).Should().Be("C-100");
        (await ColumnAsync<string>("ship_postcode", order.Id)).Should().Be("4020");
    }

    [Fact]
    public async Task Find_EnumAliasStored_ReadsTheValue() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        await using (var session = NewSession())
            await session.ExecuteAsync($"UPDATE typed_orders SET status = 'Canceled' WHERE id = {order.Id}", Ct);

        (await LoadAsync(order.Id))!.Status.Should().Be(TypedOrderStatus.Cancelled);
    }

    [Fact]
    public async Task Find_UnknownEnumName_Throws() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        await using (var session = NewSession())
            await session.ExecuteAsync($"UPDATE typed_orders SET status = 'Lost' WHERE id = {order.Id}", Ct);

        var act = () => LoadAsync(order.Id);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'Lost'*TypedOrderStatus*");
    }

    [Fact]
    public async Task Find_FlattenedValueObjectPartlyNull_Throws() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        await using (var session = NewSession())
            await session.ExecuteAsync($"UPDATE typed_orders SET ship_street = NULL WHERE id = {order.Id}", Ct);

        var act = () => LoadAsync(order.Id);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'ship_street'*'ShipTo'*");
    }

    [Fact]
    public async Task Insert_InstantWithAnOffset_IsStoredAsUtc() {
        SkipUnlessAvailable();
        var local = new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.FromHours(2));
        var order = await StoreAsync(SparseOrder() with { PlacedAt = local, PaidAt = local });

        var found = (await LoadAsync(order.Id))!;

        found.PlacedAt.Should().Be(local);
        found.PlacedAt.Offset.Should().Be(TimeSpan.Zero);
        found.PaidAt!.Value.Offset.Should().Be(TimeSpan.Zero);
        // A hand-written statement binds the same instant as UTC too, so it matches whatever offset it is given.
        await using var session = NewSession();
        var matches = await session.QueryAsync<TypedOrder>(
            $"SELECT * FROM typed_orders WHERE id = {order.Id} AND placed_at = {local}", Ct);
        matches.Should().ContainSingle();
    }

    [Fact]
    public async Task UpdateRow_ChangesEveryMappedType_AndReturnsTheStoredRow() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        var changed = SparseOrder() with { Id = order.Id, Version = order.Version };

        await using var session = NewSession();
        var result = await session.UpdateAsync(changed, Ct);

        var expected = changed with { Version = order.Version + 1 };
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expected);
        (await LoadAsync(order.Id)).Should().Be(expected);
    }

    [Fact]
    public async Task UpdateByKey_AssignsConvertedEnumAndFlattenedProperties() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());

        await using var session = NewSession();
        var updated = await session.UpdateAsync(
            TypedOrder.ByKey(order.Id),
            TypedOrder.Set.Customer(new CustomerCode("C-300")),
            TypedOrder.Set.Status(TypedOrderStatus.Cancelled),
            TypedOrder.Set.Escalation(TypedPriority.High),
            TypedOrder.Set.Code(77),
            TypedOrder.Set.Total(new Money(99.99m, "CHF")),
            TypedOrder.Set.ShipTo(null),
            TypedOrder.Set.Note(new TypedOrderNote { Text = "changed", Priority = 5 }));

        updated.Should().BeTrue();
        (await LoadAsync(order.Id)).Should().Be(order with {
            Customer = new CustomerCode("C-300"),
            Status = TypedOrderStatus.Cancelled,
            Escalation = TypedPriority.High,
            Code = 77,
            Total = new Money(99.99m, "CHF"),
            ShipTo = null,
            Note = new TypedOrderNote { Text = "changed", Priority = 5 },
            Version = order.Version + 1
        });
    }

    [Fact]
    public async Task UpdateByRow_AssignsANullableFlattenedValueObject() {
        SkipUnlessAvailable();
        var order = await StoreAsync(SparseOrder());

        await using var session = NewSession();
        var result = await session.UpdateAsync(
            order,
            TypedOrder.Set.Discount(new Money(5m, "USD")),
            TypedOrder.Set.ShipTo(new TypedAddress { Street = "Side Road 2", City = "Wels" }),
            TypedOrder.Set.PreviousStatus(TypedOrderStatus.Shipped));

        result.Value.Should().Be(order with {
            Discount = new Money(5m, "USD"),
            ShipTo = new TypedAddress { Street = "Side Road 2", City = "Wels" },
            PreviousStatus = TypedOrderStatus.Shipped,
            Version = order.Version + 1
        });
    }

    [Fact]
    public async Task UpdateByKey_FlattenedValueObjectAssignedTwice_IsRefusedBeforeAnyStatement() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());

        await using var session = NewSession();
        var act = async () => await session.UpdateAsync(
            TypedOrder.ByKey(order.Id),
            TypedOrder.Set.Total(new Money(1m, "EUR")),
            TypedOrder.Set.Total(new Money(2m, "EUR")));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'total_amount' twice*");
        (await LoadAsync(order.Id)).Should().Be(order);
    }

    [Fact]
    public async Task KeyStatements_KeyIsATextEnum_FindAndDeleteByIt() {
        SkipUnlessAvailable();
        var owner = new TypedStatusOwner(TypedOrderStatus.Shipped, TypedOrderId.New());
        await using var session = NewSession();
        await session.DeleteAsync(TypedStatusOwner.ByKey(TypedOrderStatus.Shipped), Ct);
        await session.InsertAsync(owner, Ct);

        (await session.FindAsync(TypedStatusOwner.ByKey(TypedOrderStatus.Shipped), Ct)).Should().Be(owner);
        (await session.FindAsync(TypedStatusOwner.ByKey(TypedOrderStatus.Open), Ct)).Should().BeNull();
        (await session.DeleteAsync(TypedStatusOwner.ByKey(TypedOrderStatus.Shipped), Ct)).Should().BeTrue();
    }

    // ---- Hand-written statements bind the same values the mapper does ------------------------------------

    [Fact]
    public async Task HandWrittenStatement_TypedIdEnumAndConvertedValue_BindAsTheirColumnsStoreThem() {
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        var customer = new CustomerCode("C-100");

        await using var session = NewSession();
        var found = await session.QueryAsync<TypedOrder>(
            $"""
             SELECT * FROM typed_orders
             WHERE id = {order.Id} AND status = {TypedOrderStatus.Shipped} AND customer = {customer}
               AND priority = {TypedPriority.High} AND flags = {TypedOrderFlags.Gift | TypedOrderFlags.Express}
             """, Ct);

        found.Should().ContainSingle().Which.Should().Be(order);
    }

    [Fact]
    public async Task HandWrittenStatement_InListOfTypedIds_ExpandsToTheirValues() {
        SkipUnlessAvailable();
        var first = await StoreAsync(FullOrder());
        var second = await StoreAsync(SparseOrder());
        await StoreAsync(SparseOrder());
        TypedOrderId[] ids = [first.Id, second.Id];
        List<TypedOrderStatus> statuses = [TypedOrderStatus.Open, TypedOrderStatus.Shipped];

        await using var session = NewSession();
        var found = await session.QueryAsync<TypedOrder>(
            $"SELECT * FROM typed_orders WHERE id IN {ids} AND status IN {statuses}", Ct);

        found.Select(static order => order.Id).Should().BeEquivalentTo(ids);
    }

    // ---- One value (spec 0048) ---------------------------------------------------------------------------------

    [Fact]
    public async Task QueryValue_ReadsEachTypeAsTheRecordReadsItsColumn() {
        // Spec 0048, FR-003: a converted id, a converted class, an enum by name and by number, dates and an instant.
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        await using var session = NewSession();
        (await session.QueryValueAsync<TypedOrderId>($"SELECT id FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(order.Id);
        (await session.QueryValueAsync<CustomerCode>($"SELECT customer FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(new CustomerCode("C-100"));
        (await session.QueryValueAsync<TypedOrderStatus>($"SELECT status FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(TypedOrderStatus.Shipped);
        (await session.QueryValueAsync<TypedPriority>($"SELECT priority FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(TypedPriority.High);
        (await session.QueryValueAsync<TypedOrderId?>($"SELECT id FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(order.Id);
        (await session.QueryValueAsync<TypedOrderStatus?>(
                $"SELECT previous_status FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(TypedOrderStatus.Open);
        (await session.QueryValueAsync<DateOnly>($"SELECT due_on FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(new DateOnly(2026, 7, 1));
        (await session.QueryValueAsync<TimeOnly>($"SELECT cut_off FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(new TimeOnly(16, 30));
        var placedAt = await session.QueryValueAsync<DateTimeOffset>(
            $"SELECT placed_at FROM typed_orders WHERE id = {order.Id}", Ct);
        placedAt.Should().Be(order.PlacedAt);
        placedAt.Offset.Should().Be(TimeSpan.Zero);
        (await session.QueryValueAsync<int>($"SELECT version FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(1);
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().Be(1);
    }

    [Fact]
    public async Task QueryValue_OfAValueTheProviderCannotRead_ThrowsNamingBothTypes() {
        // Spec 0048, FR-004: never default.
        SkipUnlessAvailable();
        var order = await StoreAsync(FullOrder());
        await using var session = NewSession();

        var read = () => session.QueryValueAsync<Guid>($"SELECT customer FROM typed_orders WHERE id = {order.Id}", Ct);

        (await read.Should().ThrowAsync<InvalidCastException>()).Which.Message.Should().Contain("customer")
            .And.Contain("System.Guid");
    }

    [Fact]
    public async Task QueryValue_OfOtherThanOneRowOrColumn_Throws() {
        // Spec 0048, FR-006, FR-007.
        SkipUnlessAvailable();
        var first = await StoreAsync(FullOrder());
        var second = await StoreAsync(SparseOrder());
        await using var session = NewSession();

        var none = () => session.QueryValueAsync<int>($"SELECT version FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct);
        var two = () => session.QueryValueAsync<int>($"SELECT version FROM typed_orders WHERE id IN ({first.Id}, {second.Id})", Ct);
        var columns = () => session.QueryValueAsync<int>($"SELECT version, code FROM typed_orders WHERE id = {first.Id}", Ct);
        var columnsOrDefault = () => session.QueryValueOrDefaultAsync<int>(
            $"SELECT version, code FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct);
        var columnsOfRows = () => session.QueryValuesAsync<int>(
            $"SELECT version, code FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct);

        (await none.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("no row");
        (await two.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("more than one row");
        (await columns.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("2 columns");
        // The column count is checked before a row is read, so even a statement that returns no row is refused.
        (await columnsOrDefault.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("2 columns");
        (await columnsOfRows.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("2 columns");
    }

    [Fact]
    public async Task QueryValue_OfNull_IsNullOnlyForANullableValueType() {
        // Spec 0048, FR-007.
        SkipUnlessAvailable();
        var order = await StoreAsync(SparseOrder());
        await using var session = NewSession();

        (await session.QueryValueAsync<DateOnly?>($"SELECT delivered_on FROM typed_orders WHERE id = {order.Id}", Ct))
            .Should().BeNull();
        var value = () => session.QueryValueAsync<DateOnly>($"SELECT delivered_on FROM typed_orders WHERE id = {order.Id}", Ct);
        var text = () => session.QueryValueAsync<string>($"SELECT ship_street FROM typed_orders WHERE id = {order.Id}", Ct);

        (await value.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("delivered_on");
        (await text.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("ship_street");
    }

    [Fact]
    public async Task QueryValueOrDefault_OfNoRowOrNull_IsDefault_AndOfTwoRows_Throws() {
        // Spec 0048, FR-008.
        SkipUnlessAvailable();
        var first = await StoreAsync(FullOrder());
        var second = await StoreAsync(SparseOrder());
        await using var session = NewSession();

        (await session.QueryValueOrDefaultAsync<string>(
            $"SELECT ship_street FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct)).Should().BeNull();
        (await session.QueryValueOrDefaultAsync<int>(
            $"SELECT version FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct)).Should().Be(0);
        (await session.QueryValueOrDefaultAsync<string>(
            $"SELECT ship_street FROM typed_orders WHERE id = {second.Id}", Ct)).Should().BeNull();
        (await session.QueryValueOrDefaultAsync<string>(
            $"SELECT ship_street FROM typed_orders WHERE id = {first.Id}", Ct)).Should().Be("Main Street 1");
        var two = () => session.QueryValueOrDefaultAsync<int?>(
            $"SELECT version FROM typed_orders WHERE id IN ({first.Id}, {second.Id})", Ct);

        await two.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task QueryValues_ReadsEveryRowInOrder() {
        // Spec 0048, FR-009.
        SkipUnlessAvailable();
        var first = await StoreAsync(FullOrder());
        var second = await StoreAsync(SparseOrder());
        await using var session = NewSession();

        (await session.QueryValuesAsync<TypedOrderId>(
                $"SELECT id FROM typed_orders WHERE id IN ({first.Id}, {second.Id}) ORDER BY customer", Ct))
            .Should().Equal(first.Id, second.Id);
        (await session.QueryValuesAsync<DateOnly?>(
                $"SELECT delivered_on FROM typed_orders WHERE id IN ({first.Id}, {second.Id}) ORDER BY customer", Ct))
            .Should().Equal(new DateOnly(2026, 7, 3), null);
        (await session.QueryValuesAsync<int>($"SELECT version FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct))
            .Should().BeEmpty();
        var nulls = () => session.QueryValuesAsync<DateOnly>(
            $"SELECT delivered_on FROM typed_orders WHERE id IN ({first.Id}, {second.Id})", Ct);

        await nulls.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task QueryValue_OfObjectOrAnEnumWithoutStorage_IsNotSupported() {
        // Spec 0048, FR-005.
        SkipUnlessAvailable();
        await using var session = NewSession();

        var asObject = () => session.QueryValueAsync<object>($"SELECT 1", Ct);
        var unmapped = () => session.QueryValueAsync<UnmappedShade>($"SELECT 1", Ct);
        // Refused before the statement runs, so a missing row or a NULL does not let it through.
        var noRow = () => session.QueryValueOrDefaultAsync<object>(
            $"SELECT version FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct);
        var noRows = () => session.QueryValuesAsync<UnmappedShade?>(
            $"SELECT version FROM typed_orders WHERE id = {TypedOrderId.New()}", Ct);

        await asObject.Should().ThrowAsync<NotSupportedException>();
        (await unmapped.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should().Contain(nameof(UnmappedShade));
        await noRow.Should().ThrowAsync<NotSupportedException>();
        await noRows.Should().ThrowAsync<NotSupportedException>();
    }

    /// <summary>An enum no record, converter or <c>[SqlEnum]</c> gives a storage.</summary>
    public enum UnmappedShade {
        Light,
        Dark
    }
}

/// <summary>The one JSON accessor the static mappers of the mapped-type rows serialize through.</summary>
internal static class SqlMappedTypesJson {
    private static readonly IElarionJsonSerialization Serialization = Create();

    public static void Install() {
        ElarionSqlJson.Use(Serialization);
    }

    private static IElarionJsonSerialization Create() {
        var services = new ServiceCollection();
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(SqlMappedTypesJsonContext.Default));
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();
    }
}
