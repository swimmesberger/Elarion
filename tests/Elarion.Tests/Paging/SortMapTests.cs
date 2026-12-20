using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Paging;
using Xunit;

namespace Elarion.Tests.Paging;

public sealed class SortMapTests {
    private sealed record Row(int Id, string Name);

    private static readonly Row[] Rows = [
        new(1, "charlie"),
        new(2, "alice"),
        new(3, "bob")
    ];

    [Fact]
    public void Apply_NoSort_UsesDefaultKeyAscending() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        var ids = map.Apply(Rows.AsQueryable(), null).Select(r => r.Id).ToArray();

        ids.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Apply_NamedKeyDescending_SortsByThatKey() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        var names = map.Apply(Rows.AsQueryable(), "-name").Select(r => r.Name).ToArray();

        names.Should().Equal("charlie", "bob", "alice");
    }

    [Fact]
    public void Apply_KeyIsCaseInsensitive() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        var names = map.Apply(Rows.AsQueryable(), "-NAME").Select(r => r.Name).ToArray();

        names.Should().Equal("charlie", "bob", "alice");
    }

    [Fact]
    public void Apply_UnknownKey_FallsBackToDefaultAscending() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        var ids = map.Apply(Rows.AsQueryable(), "-unknown").Select(r => r.Id).ToArray();

        ids.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Build_SnapshotsBuilder_LaterMutationDoesNotLeak() {
        var builder = SortMap<Row>.CreateBuilder("id", r => r.Id);
        var map = builder.Build();
        builder.Add("name", r => r.Name);

        var ids = map.Apply(Rows.AsQueryable(), "name").Select(r => r.Id).ToArray();

        ids.Should().Equal(1, 2, 3);
    }

    private sealed record RankedRow(int Id, int Rank);

    private static readonly RankedRow[] RankedRows = [
        new(1, 5),
        new(2, 5),
        new(3, 1)
    ];

    [Fact]
    public void Apply_DeclaredDescendingDefault_OrdersDescending() {
        var map = SortMap<RankedRow>.CreateBuilder("id", r => r.Id, SortDirection.Descending).Build();

        var ids = map.Apply(RankedRows.AsQueryable(), null).Select(r => r.Id).ToArray();

        ids.Should().Equal(3, 2, 1);
    }

    [Fact]
    public void Apply_PlusPrefix_OverridesDeclaredDescendingToAscending() {
        var map = SortMap<RankedRow>.CreateBuilder("id", r => r.Id, SortDirection.Descending).Build();

        var ids = map.Apply(RankedRows.AsQueryable(), "+id").Select(r => r.Id).ToArray();

        ids.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Apply_CompositeTiebreaker_BreaksTiesByTrailingColumn() {
        var map = SortMap<RankedRow>.CreateBuilder("rank", r => r.Rank).ThenBy(r => r.Id).Build();

        var ids = map.Apply(RankedRows.AsQueryable(), "rank").Select(r => r.Id).ToArray();

        // Rank ascending puts row 3 (rank 1) first; the rank-5 tie is broken by Id ascending.
        ids.Should().Equal(3, 1, 2);
    }

    [Fact]
    public void Apply_MinusPrefix_FlipsPrimaryButLeavesTiebreakerFixed() {
        var map = SortMap<RankedRow>.CreateBuilder("rank", r => r.Rank).ThenBy(r => r.Id).Build();

        var ids = map.Apply(RankedRows.AsQueryable(), "-rank").Select(r => r.Id).ToArray();

        // Rank descending puts the rank-5 group first; its tiebreaker stays Id ascending (1, 2), then rank 1.
        ids.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Apply_BareKey_UsesTheKeysDeclaredDirection() {
        // A bare key is not "ascending": it is the key's declared direction. Ascending on a descending key is "+key".
        var map = SortMap<RankedRow>.CreateBuilder("id", r => r.Id)
            .Add("rank", r => r.Rank, SortDirection.Descending).ThenBy(r => r.Id)
            .Build();

        map.Apply(RankedRows.AsQueryable(), "rank").Select(r => r.Id).ToArray().Should().Equal(1, 2, 3);
        map.Apply(RankedRows.AsQueryable(), "+rank").Select(r => r.Id).ToArray().Should().Equal(3, 1, 2);
    }

    [Fact]
    public void Keys_ListEachKeyInDeclarationOrderWithItsDeclaredDirection() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id, SortDirection.Descending)
            .Add("name", r => r.Name)
            .Build();

        map.Keys.Should().Equal(
            new SortKey("id", SortDirection.Descending, true),
            new SortKey("name", SortDirection.Ascending, false));
    }

    [Fact]
    public void Keys_ReAddedKeyKeepsItsPositionWithTheLastDeclaration() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id)
            .Add("name", r => r.Name)
            .Add("id", r => r.Id, SortDirection.Descending)
            .Build();

        map.Keys.Should().Equal(
            new SortKey("id", SortDirection.Descending, true),
            new SortKey("name", SortDirection.Ascending, false));
    }

    [Fact]
    public void Validate_KnownPrefixedOrBlankKey_Passes() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        map.Validate("-NAME").Should().BeNull();
        map.Validate("+id").Should().BeNull();
        map.Validate("  ").Should().BeNull();
        map.Validate(null).Should().BeNull();
    }

    [Fact]
    public void Validate_UnknownKey_FailsWithAFieldErrorNamingTheAllowedKeys() {
        var map = SortMap<Row>.CreateBuilder("id", r => r.Id).Add("name", r => r.Name).Build();

        var error = map.Validate("-unknown", "orderBy");

        error!.Kind.Should().Be(ErrorKind.Validation);
        error.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        var data = error.Data.Should().BeOfType<ValidationErrorData>().Subject;
        data.FieldErrors!["orderBy"].Should().ContainSingle()
            .Which.Should().Be("Unknown sort key 'unknown'. Allowed keys: id, name.");
    }

    private sealed record Contact(int Id, string City, string Name);

    private static readonly Contact[] Contacts = [
        new(1, "Linz", "Bauer"),
        new(2, "Graz", "Huber"),
        new(3, "Linz", "Auer"),
        new(4, "Graz", "Huber"),
        new(5, "Wien", "Auer")
    ];

    private static readonly SortMap<Contact> ContactSort = SortMap<Contact>
        .CreateBuilder("id", c => c.Id)
        .Add("city", c => c.City)
        .ThenBy(c => c.Id, SortDirection.Descending)
        .Add("name", c => c.Name, SortDirection.Descending)
        .ThenBy(c => c.Id)
        .Build();

    [Fact]
    public void Apply_SeveralKeys_OrderLeftToRight_ThenTheLastKeysTiebreakers() {
        var ids = ContactSort.Apply(Contacts.AsQueryable(), "+city,-name").Select(c => c.Id).ToArray();

        // Graz (Huber 2, Huber 4: tie broken by name's tiebreaker, Id ascending), Linz (Bauer, Auer), Wien.
        ids.Should().Equal(2, 4, 1, 3, 5);
    }

    [Fact]
    public void Apply_SeveralKeys_BareKeyKeepsItsDeclaredDirection_AndSpacesAreIgnored() {
        // A bare "name" is descending (its declaration); "+name" is ascending.
        ContactSort.Apply(Contacts.AsQueryable(), " city , name ").Select(c => c.Id).ToArray()
            .Should().Equal(2, 4, 1, 3, 5);
        ContactSort.Apply(Contacts.AsQueryable(), "-city,+name").Select(c => c.Id).ToArray()
            .Should().Equal(5, 3, 1, 2, 4);
    }

    [Fact]
    public void Apply_SingleKey_KeepsItsOwnTiebreakers() {
        // city's own tiebreaker is Id descending: Graz 4, 2; Linz 3, 1; Wien 5.
        ContactSort.Apply(Contacts.AsQueryable(), "city").Select(c => c.Id).ToArray().Should().Equal(4, 2, 3, 1, 5);
    }

    [Theory]
    [InlineData("city,city")]
    [InlineData("city,-CITY")]
    [InlineData("city,unknown")]
    [InlineData("city,")]
    [InlineData("city,name,id,city")]
    public void Apply_RefusedSort_FallsBackToTheDefault(string sort) {
        ContactSort.Apply(Contacts.AsQueryable(), sort).Select(c => c.Id).ToArray().Should().Equal(1, 2, 3, 4, 5);
    }

    [Fact]
    public void Validate_SeveralKnownKeys_Pass() {
        ContactSort.Validate("+city,-name").Should().BeNull();
        ContactSort.Validate("city,name,id").Should().BeNull();
    }

    [Theory]
    [InlineData("city,-City", "Sort key 'City' is repeated. Allowed keys: id, city, name.")]
    [InlineData("city,zip", "Unknown sort key 'zip'. Allowed keys: id, city, name.")]
    [InlineData("city,", "Unknown sort key ''. Allowed keys: id, city, name.")]
    [InlineData("city,name,id,city", "A sort combines at most 3 keys. Allowed keys: id, city, name.")]
    public void Validate_RefusedSort_FailsWithTheSortCode(string sort, string expected) {
        var error = ContactSort.Validate(sort);

        error!.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        error.Message.Should().Be(expected);
        error.Data.Should().BeOfType<ValidationErrorData>().Subject.FieldErrors!["sort"].Should().Equal(expected);
    }

    [Fact]
    public void Validate_MessageHook_FormatsTheRefusal() {
        var error = ContactSort.Validate("plz", "orderBy", refusal =>
            $"Unbekannter Sortierschlüssel „{refusal.Key}“ ({refusal.Reason}, {refusal.AllowedKeys.Count} erlaubt).");

        const string expected = "Unbekannter Sortierschlüssel „plz“ (UnknownKey, 3 erlaubt).";
        error!.Message.Should().Be(expected);
        error.Data.Should().BeOfType<ValidationErrorData>().Subject.FieldErrors!["orderBy"].Should().Equal(expected);
    }

    [Fact]
    public void MaxLevels_One_AllowsASingleKeyOnly() {
        var map = SortMap<Contact>.CreateBuilder("id", c => c.Id).Add("city", c => c.City).MaxLevels(1).Build();

        map.MaxLevels.Should().Be(1);
        map.Validate("city").Should().BeNull();
        map.Validate("city,id")!.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        ContactSort.MaxLevels.Should().Be(SortMap<Contact>.DefaultMaxLevels);
    }

    [Fact]
    public void MaxLevels_BelowOne_Throws() {
        var act = () => SortMap<Contact>.CreateBuilder("id", c => c.Id).MaxLevels(0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Validate_HostileSortOfManyKeys_IsRefusedWithoutLookingUpEveryKey() {
        // 200,000 keys in one parameter: refused on the level count, in one pass over the text.
        var hostile = string.Join(',', Enumerable.Repeat("city", 200_000));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = ContactSort.Validate(hostile);
        var ids = ContactSort.Apply(Contacts.AsQueryable(), hostile).Select(c => c.Id).ToArray();
        watch.Stop();

        error!.Message.Should().StartWith("A sort combines at most 3 keys.");
        ids.Should().Equal(1, 2, 3, 4, 5);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    // ---- Spec 0087: sort key families (ADR-0122) -----------------------------------------------------

    private sealed record Listing(int Id, string Name, decimal? Built, decimal? Area);

    private static readonly Listing[] Listings = [
        new(1, "cleo", 1990m, 80m),
        new(2, "ada", null, 120m),
        new(3, "bob", 1975m, null),
        new(4, "bob", 1990m, 95m),
        new(5, "dan", null, 60m),
        new(6, "bob", 1990m, 70m)
    ];

    // The family's tiebreaker is Id descending and name's Id ascending, so a test sees whose tiebreakers apply.
    private static readonly SortMap<Listing> ListingSort = SortMap<Listing>
        .CreateBuilder("name", l => l.Name).ThenBy(l => l.Id)
        .AddFamily("field:").ThenBy(l => l.Id, SortDirection.Descending)
        .Build();

    private static SortMap<Listing> BoundListingSort(List<string>? asked = null) {
        return ListingSort.WithFamily("field:", name => {
            asked?.Add(name);
            return name switch {
                "built" => SortKeySelector<Listing>.By(l => l.Built),
                "area" => SortKeySelector<Listing>.By(l => l.Area),
                _ => null
            };
        });
    }

    private static int[] Ids(SortMap<Listing> map, string? sort) {
        return map.Apply(Listings.AsQueryable(), sort).Select(static l => l.Id).ToArray();
    }

    // A refused sort's SortRefusal, read through the message hook.
    private static (AppError? Error, SortRefusal? Refusal) Refusal(SortKeySet map, string sort) {
        SortRefusal? refusal = null;
        var error = map.Validate(sort, message: r => {
            refusal = r;
            return "refused";
        });
        return (error, refusal);
    }

    [Fact]
    public void FamilyKey_OrdersByTheResolvedValue_InTheFamilysDirection_ThenTheFamilysTiebreakers() {
        // Built ascending (LINQ to objects puts nulls first): none 5, 2; 1975 3; 1990 6, 4, 1 (Id descending).
        Ids(BoundListingSort(), "field:built").Should().Equal(5, 2, 3, 6, 4, 1);
        BoundListingSort().Validate("field:built").Should().BeNull();
    }

    [Fact]
    public void FamilyKeyDescending_FlipsTheValue_AndTheTiebreakersKeepTheirDirection() {
        Ids(BoundListingSort(), "-field:built").Should().Equal(6, 4, 1, 3, 5, 2);
    }

    [Fact]
    public void FamilyKeyAsTheLastKey_BringsTheFamilysTiebreakers() {
        // ada; bob by built descending (1990: 6, 4 by the family's Id descending, then 1975: 3); cleo; dan.
        Ids(BoundListingSort(), "+name,-field:built").Should().Equal(2, 6, 4, 3, 1, 5);
    }

    [Fact]
    public void FamilyKeyBeforeADeclaredKey_TakesTheTiebreakersOfTheDeclaredKey() {
        // Built ascending, then name, then name's tiebreaker Id ascending: none ada 2, dan 5; 1975 3; 1990 bob 4, 6, cleo 1.
        Ids(BoundListingSort(), "field:built,name").Should().Equal(2, 5, 3, 4, 6, 1);
    }

    [Fact]
    public void SelectorWithNullsLast_PutsRowsWithoutAValueAfterEveryRow_InBothDirections() {
        var map = ListingSort.WithFamily("field:", name =>
            name == "built" ? SortKeySelector<Listing>.By(l => l.Built, SortNulls.Last) : null);

        Ids(map, "field:built").Should().Equal(3, 6, 4, 1, 5, 2);
        Ids(map, "-field:built").Should().Equal(6, 4, 1, 3, 5, 2);
    }

    [Fact]
    public void SelectorWithNullsFirst_PutsRowsWithoutAValueBeforeEveryRow_InBothDirections() {
        var map = ListingSort.WithFamily("field:", name =>
            name == "built" ? SortKeySelector<Listing>.By(l => l.Built, SortNulls.First) : null);

        Ids(map, "field:built").Should().Equal(5, 2, 3, 6, 4, 1);
        Ids(map, "-field:built").Should().Equal(5, 2, 6, 4, 1, 3);
    }

    [Fact]
    public void SelectorOfAValueThatIsNeverNull_RefusesToPlaceNulls() {
        var act = () => SortKeySelector<Listing>.By(l => l.Id, SortNulls.Last);

        act.Should().Throw<ArgumentException>().WithParameterName("nulls");
        SortKeySelector<Listing>.By(l => l.Id).Nulls.Should().Be(SortNulls.Default);
    }

    [Fact]
    public void FamilyKeyTheResolverDoesNotKnow_IsRefusedAsAnUnknownKey_AndApplyOrdersByTheDefault() {
        var map = BoundListingSort();

        var (error, refusal) = Refusal(map, "field:unknown");

        error!.Kind.Should().Be(ErrorKind.Validation);
        error.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        refusal!.Reason.Should().Be(SortRefusalReason.UnknownKey);
        refusal.Key.Should().Be("field:unknown");
        // The default key: name, then Id ascending.
        Ids(map, "field:unknown").Should().Equal(2, 3, 4, 6, 1, 5);
    }

    [Fact]
    public void FamilyKeyOfAMapWithoutABoundResolver_IsRefusedTheSameWay() {
        var (error, refusal) = Refusal(ListingSort, "field:built");

        error!.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        refusal!.Reason.Should().Be(SortRefusalReason.UnknownKey);
        refusal.Key.Should().Be("field:built");
        Ids(ListingSort, "field:built").Should().Equal(2, 3, 4, 6, 1, 5);
    }

    [Fact]
    public void FamilyKeyWithoutAName_IsRefusedAsAnUnknownKey() {
        var asked = new List<string>();

        var (_, refusal) = Refusal(BoundListingSort(asked), "field:");

        refusal!.Reason.Should().Be(SortRefusalReason.UnknownKey);
        refusal.Key.Should().Be("field:");
        asked.Should().BeEmpty();
    }

    [Fact]
    public void FamilyKeyNamedTwice_InAnotherCase_IsRefusedAsARepeatedKey() {
        var (_, refusal) = Refusal(BoundListingSort(), "field:built,field:BUILT");

        refusal!.Reason.Should().Be(SortRefusalReason.RepeatedKey);
        refusal.Key.Should().Be("field:BUILT");
        // Two keys of the family with different names are no repetition.
        BoundListingSort().Validate("field:built,-field:area").Should().BeNull();
    }

    [Fact]
    public void FamilyKeysAboveTheLevelCap_AreRefusedForTooManyKeys_WithoutAskingTheResolver() {
        var asked = new List<string>();

        var (_, refusal) = Refusal(BoundListingSort(asked), "field:built,name,field:area,-field:other");
        var ids = Ids(BoundListingSort(asked), "field:built,name,field:area,-field:other");

        refusal!.Reason.Should().Be(SortRefusalReason.TooManyKeys);
        asked.Should().BeEmpty();
        ids.Should().Equal(2, 3, 4, 6, 1, 5);
    }

    [Fact]
    public void Refusal_WithoutAMessageHook_NamesTheAllowedKeysAndEachFamilysPrefix() {
        var map = SortMap<Listing>
            .CreateBuilder("name", l => l.Name)
            .AddFamily("field:")
            .AddFamily("calc:")
            .Build();

        map.Validate("field:built")!.Message.Should().Be("Unknown sort key 'field:built'. Allowed keys: name, field:*, calc:*.");
        Refusal(map, "zip").Refusal!.KeyFamilies.Select(static f => f.Prefix).Should().Equal("field:", "calc:");
    }

    [Fact]
    public void FamilyKey_ReachesTheResolverWithItsNameAsTheRequestWroteIt() {
        var asked = new List<string>();

        BoundListingSort(asked).Validate(" -FIELD:Built ");

        asked.Should().Equal("Built");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("field,")]
    [InlineData("my field:")]
    [InlineData("field:\t")]
    [InlineData("+field:")]
    [InlineData("-field:")]
    public void Family_WithAPrefixThatCannotBeRead_IsRefusedWhenDeclared(string prefix) {
        var builder = SortMap<Listing>.CreateBuilder("name", l => l.Name);

        var act = () => builder.AddFamily(prefix);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Map_WithADeclaredKeyThatStartsWithAFamilysPrefix_IsRefusedWhenBuilt(bool keyFirst) {
        var builder = SortMap<Listing>.CreateBuilder("name", l => l.Name);
        if (keyFirst) builder.Add("fieldOrder", l => l.Id).AddFamily("FIELD");
        else builder.AddFamily("FIELD").Add("fieldOrder", l => l.Id);

        var act = () => builder.Build();

        act.Should().Throw<ArgumentException>().WithMessage("*fieldOrder*FIELD*");
    }

    [Fact]
    public void Map_WithAFamilyWhosePrefixStartsWithAnothers_IsRefusedWhenBuilt() {
        var act = () => SortMap<Listing>.CreateBuilder("name", l => l.Name).AddFamily("field:").AddFamily("field:x:").Build();

        act.Should().Throw<ArgumentException>().WithMessage("*field:x:*field:*");
    }

    [Fact]
    public void WithFamily_ForAPrefixTheMapDoesNotDeclare_Throws() {
        var act = () => ListingSort.WithFamily("calc:", _ => null);

        act.Should().Throw<ArgumentException>().WithParameterName("prefix");
    }

    [Fact]
    public void WithFamily_ReturnsAMapWithTheSameDeclarations_AndLeavesTheMapItIsCalledOnUnbound() {
        var bound = ListingSort.WithFamily("FIELD:", _ => SortKeySelector<Listing>.By(l => l.Built));

        bound.Should().NotBeSameAs(ListingSort);
        bound.Keys.Should().BeSameAs(ListingSort.Keys);
        bound.KeyFamilies.Should().Equal(new SortKeyFamily("field:", SortDirection.Ascending));
        bound.MaxLevels.Should().Be(ListingSort.MaxLevels);
        Ids(bound, null).Should().Equal(Ids(ListingSort, null));
        bound.Validate("field:built").Should().BeNull();
        ListingSort.Validate("field:built").Should().NotBeNull();
    }

    [Fact]
    public void KeyFamilies_ListEachFamilyInDeclarationOrder_AndAReAddedPrefixKeepsItsPosition() {
        var map = SortMap<Listing>
            .CreateBuilder("name", l => l.Name)
            .AddFamily("field:", SortDirection.Descending)
            .AddFamily("calc:")
            .AddFamily("Field:")
            .Build();

        map.KeyFamilies.Should().Equal(
            new SortKeyFamily("Field:", SortDirection.Ascending),
            new SortKeyFamily("calc:", SortDirection.Ascending));
        ContactSort.KeyFamilies.Should().BeEmpty();
    }

    [Fact]
    public void FamilyDeclaredDescending_AppliesItsDirectionToABareKey() {
        var map = SortMap<Listing>
            .CreateBuilder("name", l => l.Name)
            .AddFamily("field:", SortDirection.Descending).ThenBy(l => l.Id)
            .Build()
            .WithFamily("field:", name => name == "area" ? SortKeySelector<Listing>.By(l => l.Area, SortNulls.Last) : null);

        Ids(map, "field:area").Should().Equal(2, 4, 1, 6, 5, 3);
        Ids(map, "+field:area").Should().Equal(5, 6, 1, 4, 2, 3);
    }

    [Fact]
    public void TwoFamilies_EachBound_CombineInOneSort() {
        var map = SortMap<Listing>
            .CreateBuilder("name", l => l.Name)
            .AddFamily("field:").ThenBy(l => l.Id, SortDirection.Descending)
            .AddFamily("calc:").ThenBy(l => l.Id)
            .Build()
            .WithFamily("field:", name => name == "built" ? SortKeySelector<Listing>.By(l => l.Built) : null)
            .WithFamily("calc:", name => name == "size" ? SortKeySelector<Listing>.By(l => l.Area, SortNulls.Last) : null);

        // Built ascending (nulls first): ada 120, dan 60 by size descending; 1975 bob; 1990 by size descending 95, 80, 70.
        Ids(map, "field:built,-calc:size").Should().Equal(2, 5, 3, 4, 1, 6);
        map.Validate("field:built,-calc:size").Should().BeNull();
        map.Validate("calc:built").Should().NotBeNull();
    }
}
