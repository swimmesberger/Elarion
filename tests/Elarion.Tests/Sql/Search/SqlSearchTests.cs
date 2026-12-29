using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.Authorization.PostgreSql;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping.Search;

/// <summary>
/// The acceptance scenarios of spec 0166 for the call, on PostgreSQL. Every test works among the records of an owner of its
/// own, so the tests share the two databases of the fixture.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlSearchTests(SqlSearchFixture fixture) : IClassFixture<SqlSearchFixture> {
    private static readonly SqlSortMap<SearchedClientHit> Sort = SqlSortMap<SearchedClientHit>
        .CreateBuilder("relevance", SearchedClientHit.SortBy.Position)
        .ThenBy(SearchedClientHit.SortBy.Name).ThenBy(SearchedClientHit.SortBy.Id)
        .Add("name", SearchedClientHit.SortBy.Name).ThenBy(SearchedClientHit.SortBy.Id)
        .Build();

    private static readonly SqlSortMap<SearchedTicketHit> TicketSort = SqlSortMap<SearchedTicketHit>
        .CreateBuilder("relevance", SearchedTicketHit.SortBy.Position).ThenBy(SearchedTicketHit.SortBy.Id)
        .Build();

    private static readonly SqlSearchOptions Similar = new() { SimilarWords = true };

    private readonly Guid _owner = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlSession NewSession(bool trigrams = false, ITenantContext? tenant = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession((trigrams ? fixture.Trigrams : fixture.Plain).GetRequiredService<ISqlDatabase>(), tenant: tenant);
    }

    private static ICurrentUser User(Guid id) {
        return new FakeCurrentUser { IsAuthenticated = true, UserId = id.ToString() };
    }

    private async Task<Guid> AddAsync(ISqlSession db, string name, string number = "", string email = "", Guid? owner = null) {
        var id = Guid.CreateVersion7();
        await db.InsertAsync(
            new SearchedClient { Id = id, OwnerId = owner ?? _owner, Number = number, Name = name, Email = email }, Ct);
        return id;
    }

    private Task<SearchPage<SearchedClientHit>> SearchAsync(
        ISqlSession db, string? typed, SqlSearchOptions? options = null, SearchRequest? request = null, Guid? caller = null) {
        var user = User(caller ?? _owner);
        return db.SearchPageAsync(typed, $"c.search", s =>
            $"""
             SELECT c.id, c.number, c.name, {s.Position} AS position
             FROM searched_clients c
             WHERE {SearchedClientAccess.Allows(user, ResourceOperation.Read, "c")} AND {s.Matches}
             """, request ?? new SearchRequest(), Sort, options, Ct);
    }

    private async Task<string[]> NamesAsync(ISqlSession db, string? typed, SqlSearchOptions? options = null) {
        return [.. (await SearchAsync(db, typed, options)).Items.Select(static hit => hit.Name)];
    }

    [Theory]
    [InlineData("mueller")]
    [InlineData("muller")]
    [InlineData("MÜLLER")]
    [InlineData("strassenb")]
    [InlineData("bau")]
    [InlineData("00017")]
    [InlineData("example.com")]
    [InlineData("hans.mueller@exa")]
    [InlineData("gmbh muller")]
    public async Task ARecordIsFoundByAPartOfWhatAPersonRemembers(string typed) {
        await using var db = NewSession();
        await AddAsync(db, "Müller Straßenbau GmbH", "C-2026-00017", "hans.mueller@example.com");
        await AddAsync(db, "Huber Tiefbohrung AG", "C-2026-00018", "office@huber.at");

        (await NamesAsync(db, typed)).Should().Equal("Müller Straßenbau GmbH");
    }

    [Fact]
    public async Task ARecordIsNotFound_WhenOneWordIsMissing() {
        await using var db = NewSession();
        await AddAsync(db, "Müller Straßenbau GmbH");

        (await NamesAsync(db, "muller tiefbau")).Should().BeEmpty();
    }

    [Fact]
    public async Task TheServerReadsTheSharedCasesAsTheBrowserDoes() {
        await using var db = NewSession();
        var cases = SearchTextCases.Read();

        foreach (var pair in cases.Found.Concat(cases.Missed)) {
            var owner = Guid.CreateVersion7();
            await AddAsync(db, pair[0], owner: owner);

            var page = await SearchAsync(db, pair[1], caller: owner);

            page.Total.Should().Be(cases.Found.Contains(pair) ? 1 : 0, $"'{pair[1]}' is typed for '{pair[0]}'");
        }
    }

    // SC-002: every part of three or more characters of a word, typed as it is written, without its accents, and as German
    // spells it without umlauts.
    [Fact]
    public async Task EveryPartOfAWordFindsTheRecord() {
        await using var db = NewSession();
        string[] names = [
            "Büroeinrichtung", "Søren", "Łódź", "Œuvre", "ΟΔΟΣ", "Жданов", "Aßling", "Jägerbauer", "Möbelhaus", "Þórsmörk",
            "Straßenübergang"
        ];
        foreach (var name in names) {
            var owner = Guid.CreateVersion7();
            await AddAsync(db, name, owner: owner);
            for (var start = 0; start <= name.Length - 3; start++)
                for (var length = 3; start + length <= name.Length; length++) {
                    var part = name.Substring(start, length);
                    string[] typed = [part, WithoutAccents(part), part.Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue")];
                    foreach (var spelled in typed.Distinct())
                        (await SearchAsync(db, spelled, caller: owner)).Total
                            .Should().Be(1, $"'{spelled}' is a part of '{name}'");
                }
        }

        static string WithoutAccents(string text) {
            return string.Concat(text.Normalize(NormalizationForm.FormD).Where(static c =>
                CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        }
    }

    // ---- What a person may see ----

    [Fact]
    public async Task APageAndItsTotal_HoldOnlyWhatTheCallerMaySee() {
        await using var db = NewSession(trigrams: true);
        var (alice, bob) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await AddAsync(db, "Koch Bäckerei", owner: alice);
        var shared = await AddAsync(db, "Huber Bäckerei", owner: bob);
        await AddAsync(db, "Gruber Bäckerei", owner: bob);
        await new PostgreSqlResourceGrantStore(db).GrantAsync(new ResourceGrant(
            ResourceTypeDiscriminator.For(typeof(SearchedClient)), shared.ToString(),
            ResourcePrincipal.User(alice.ToString()), ResourceOperation.Read), Ct);

        foreach (var typed in new[] { "backer", "Bäckereien" }) {
            var page = await SearchAsync(db, typed, Similar, new SearchRequest(Sort: "name"), alice);

            page.Similar.Should().Be(typed == "Bäckereien");
            page.Items.Select(static hit => hit.Name).Should().Equal("Huber Bäckerei", "Koch Bäckerei");
            page.Total.Should().Be(2, "no count tells of a hidden record");
            (await SearchAsync(db, typed, Similar, caller: Guid.CreateVersion7())).Total.Should().Be(0);
        }
    }

    [Fact]
    public async Task ASharedRecordOfAnotherTenant_IsNoHit_WhenTheStatementNamesTheTenant() {
        var (here, there) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var user = User(_owner);
        var ids = new Dictionary<Guid, Guid>();
        foreach (var tenant in new[] { here, there }) {
            await using var writer = NewSession(tenant: new InTenant(tenant));
            var id = ids[tenant] = Guid.CreateVersion7();
            await writer.InsertAsync(new SearchedTicket {
                Id = id, TenantId = tenant, OwnerId = tenant == here ? _owner : Guid.CreateVersion7(), Title = "Printer jam"
            }, Ct);
            await new PostgreSqlResourceGrantStore(writer).GrantAsync(new ResourceGrant(
                ResourceTypeDiscriminator.For(typeof(SearchedTicket)), id.ToString(),
                ResourcePrincipal.User(_owner.ToString()), ResourceOperation.Read), Ct);
        }

        await using var db = NewSession(tenant: new InTenant(here));
        var page = await db.SearchPageAsync("printer", $"t.search", s =>
            $"""
             SELECT t.id, {s.Position} AS position
             FROM searched_tickets t
             WHERE t.tenant_id = {db.TenantId<Guid>()}
               AND {SearchedTicketAccess.Allows(user, ResourceOperation.Read, "t")} AND {s.Matches}
             """, new SearchRequest(), TicketSort, cancellationToken: Ct);

        page.Total.Should().Be(1);
        page.Items.Should().ContainSingle().Which.Id.Should().Be(ids[here]);
    }

    // ---- What was last written ----

    [Fact]
    public async Task ARenamedRecordIsFoundByItsNewName_WhicheverWayItWasWritten() {
        await using var db = NewSession();
        var id = await AddAsync(db, "Maier Holz");
        await db.UpdateAsync(SearchedClient.ByKey(id), SearchedClient.Set.Name("Zeller Holz"));
        (await NamesAsync(db, "zeller")).Should().Equal("Zeller Holz");
        (await NamesAsync(db, "maier")).Should().BeEmpty();

        await db.ExecuteAsync($"UPDATE searched_clients SET name = 'Wagner Glas' WHERE id = {id}", Ct);
        (await NamesAsync(db, "wagner")).Should().Equal("Wagner Glas");
        (await NamesAsync(db, "zeller")).Should().BeEmpty();

        await db.CopyInAsync(
            [new SearchedClient { Id = Guid.CreateVersion7(), OwnerId = _owner, Number = "", Name = "Fischer Netze" }], Ct);
        (await NamesAsync(db, "fischer")).Should().Equal("Fischer Netze");
    }

    // ---- Whatever a person types ----

    [Theory]
    [InlineData("Koch\u00a0Bäckerei", 1)]
    [InlineData("Koch\tBäckerei", 1)]
    [InlineData("koch\0backerei", 1)]
    [InlineData("(koch", 1)]
    [InlineData("koch*", 1)]
    [InlineData("'; DROP TABLE searched_clients; --", 0)]
    [InlineData("[x", 0)]
    [InlineData("k.ch", 0)]
    [InlineData("%", 2)]
    [InlineData("\\", 2)]
    [InlineData("😎", 2)]
    [InlineData("\0", 2)]
    [InlineData("  ", 2)]
    [InlineData(null, 2)]
    [InlineData("\ud83d koch", 1)]
    public async Task WhateverAPersonTypesGetsAnAnswer(string? typed, int hits) {
        await using var db = NewSession();
        await AddAsync(db, "Koch Bäckerei");
        await AddAsync(db, "Huber Glas");

        (await SearchAsync(db, typed)).Total.Should().Be(hits);
    }

    // ---- Order and pages ----

    [Fact]
    public async Task AHitInTheFirstField_ComesBeforeOneInALaterField() {
        await using var db = NewSession();
        await AddAsync(db, "Alpha 4711", "C-1");
        await AddAsync(db, "Zeta", "C-4711");

        (await NamesAsync(db, "4711")).Should().Equal("Zeta", "Alpha 4711");
        (await SearchAsync(db, "4711", request: new SearchRequest(Sort: "name"))).Items.Select(static hit => hit.Name)
            .Should().Equal("Alpha 4711", "Zeta");
    }

    [Fact]
    public async Task ThePagesShowEveryHitOnce_AndNameTheSameTotal() {
        await using var db = NewSession();
        for (var i = 0; i < 7; i++) await AddAsync(db, $"Koch {i % 2}");

        var pages = new List<SearchPage<SearchedClientHit>>();
        for (var number = 1; number <= 3; number++)
            pages.Add(await SearchAsync(db, "koch", new SqlSearchOptions { MaxSize = 3 }, new SearchRequest(number, 50)));

        pages.Should().OnlyContain(static page => page.Total == 7 && page.Size == 3 && !page.Similar);
        pages.Select(static page => page.Items.Count).Should().Equal(3, 3, 1);
        pages.Select(static page => (page.HasPrevious, page.HasNext)).Should().Equal((false, true), (true, true), (true, false));
        pages.SelectMany(static page => page.Items).Select(static hit => hit.Id).Should().OnlyHaveUniqueItems();
    }

    // ---- Similar words ----

    [Theory]
    [InlineData("Hofman Druckrei", "Hofmann Druckerei")]
    [InlineData("Bäckereien", "Koch Bäckerei")]
    public async Task AMistypedWord_FindsTheRecord_AndThePageSaysSo(string typed, string expected) {
        await using var db = NewSession(trigrams: true);
        await AddAsync(db, "Hofmann Druckerei");
        await AddAsync(db, "Koch Bäckerei");

        var page = await SearchAsync(db, typed, Similar);

        page.Similar.Should().BeTrue();
        page.Items.Select(static hit => hit.Name).Should().Equal(expected);
        (await SearchAsync(db, typed)).Total.Should().Be(0, "the option is off by default");
    }

    [Fact]
    public async Task WhenARecordMatchesExactly_NoSimilarOneIsAnswered() {
        await using var db = NewSession(trigrams: true);
        await AddAsync(db, "Druckerei Hofmann");
        await AddAsync(db, "Druckerein Hofman");

        var page = await SearchAsync(db, "Druckerein", Similar);

        page.Similar.Should().BeFalse();
        page.Items.Select(static hit => hit.Name).Should().Equal("Druckerein Hofman");
    }

    [Fact]
    public async Task ANumberNoRecordHas_FindsNothing() {
        await using var db = NewSession(trigrams: true);
        await AddAsync(db, "Hofmann Druckerei", "C-2026-00041");

        (await SearchAsync(db, "00042", Similar)).Should().Match<SearchPage<SearchedClientHit>>(
            static page => page.Total == 0 && !page.Similar);
        (await SearchAsync(db, "00042 Hofman", Similar)).Total.Should().Be(0, "the number must still match");
        (await SearchAsync(db, "00041 Hofman Druckrei", Similar)).Total.Should().Be(1);
    }

    [Fact]
    public async Task TheNearestSimilarHitComesFirst_AlsoAfterANumber() {
        await using var db = NewSession(trigrams: true);
        await AddAsync(db, "Druckmaschinen Aigner", "7");
        await AddAsync(db, "Druckmaschine Zeller", "7");

        (await SearchAsync(db, "7 Druckmaschinne", Similar)).Items.Select(static hit => hit.Name)
            .Should().Equal("Druckmaschine Zeller", "Druckmaschinen Aigner");
    }

    [Fact]
    public async Task TheThresholdOfSimilarWords_StaysInsideTheStatement() {
        await using var db = NewSession(trigrams: true);
        await AddAsync(db, "Hofmann Druckerei");
        (await SearchAsync(db, "Druckrei", Similar)).Similar.Should().BeTrue();

        (await db.QueryValueAsync<string>($"SHOW pg_trgm.word_similarity_threshold", Ct)).Should().Be("0.6");
    }

    // The words are read, matched and answered alike with the index and without it.
    [Fact]
    public async Task TheIndexChangesNoHits() {
        await using var plain = NewSession();
        await using var indexed = NewSession(trigrams: true);
        string[] names = ["Koch Bäckerei", "Bäcker Huber", "Jäger AG", "Lager Wien", "Straßenbau Müller", "00042 Einkauf"];
        foreach (var name in names) {
            await AddAsync(plain, name);
            await AddAsync(indexed, name);
        }

        await indexed.ExecuteAsync($"SET enable_seqscan = off", Ct);
        foreach (var typed in new[] { "backer", "ag", "mue", "strassen", "42", "koch huber", "" })
            (await NamesAsync(indexed, typed)).Should().Equal(await NamesAsync(plain, typed), $"'{typed}' was typed");
    }

    // ---- What the page says of joined records and of stored texts ----

    // An invoice is found by its client's name although it holds no copy of it.
    [Fact]
    public async Task ARecordIsFoundByTheWordsOfTheRecordItBelongsTo() {
        var tenant = Guid.CreateVersion7();
        await using var db = NewSession(tenant: new InTenant(tenant));
        var client = await AddAsync(db, "Koch Bäckerei");
        await db.InsertAsync(new SearchedTicket {
            Id = client, TenantId = tenant, OwnerId = _owner, Title = "INV-2026-00017"
        }, Ct);

        foreach (var typed in new[] { "koch", "00017", "backerei 2026" }) {
            var page = await db.SearchPageAsync(typed, $"t.search || c.search", s =>
                $"""
                 SELECT t.id, {s.Position} AS position
                 FROM searched_tickets t JOIN searched_clients c ON c.id = t.id
                 WHERE t.tenant_id = {db.TenantId<Guid>()} AND t.owner_id = {_owner} AND {s.Matches}
                 """, new SearchRequest(), TicketSort, cancellationToken: Ct);

            page.Items.Should().ContainSingle($"'{typed}' was typed").Which.Id.Should().Be(client);
        }
    }

    // After an upgrade that folds otherwise: the column and its index are computed again. PostgreSQL 16 drops and adds it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoredTextsAreComputedAgain(bool inPlace) {
        await using var db = NewSession(trigrams: true);
        await using var unit = await db.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await db.ExecuteAsync(
            $"CREATE TABLE outdated (name text NOT NULL, search text NOT NULL GENERATED ALWAYS AS (elarion_search_text('old')) STORED)", Ct);
        await db.ExecuteAsync($"CREATE INDEX ON outdated USING gin (search gin_trgm_ops)", Ct);
        await db.ExecuteAsync($"INSERT INTO outdated (name) VALUES ('Müller')", Ct);

        if (inPlace) {
            await db.ExecuteAsync($"ALTER TABLE outdated ALTER COLUMN search SET EXPRESSION AS (elarion_search_text(name))", Ct);
        }
        else {
            await db.ExecuteAsync($"ALTER TABLE outdated DROP COLUMN search", Ct);
            await db.ExecuteAsync(
                $"ALTER TABLE outdated ADD COLUMN search text NOT NULL GENERATED ALWAYS AS (elarion_search_text(name)) STORED", Ct);
            await db.ExecuteAsync($"CREATE INDEX ON outdated USING gin (search gin_trgm_ops)", Ct);
        }

        (await db.QueryValueAsync<string>($"SELECT search FROM outdated", Ct)).Should().Be(" muller");
        (await db.QueryValueAsync<long>($"SELECT count(*) FROM pg_indexes WHERE tablename = 'outdated'", Ct)).Should().Be(1);
    }

    // ---- What is missing ----

    [Theory]
    [InlineData("koch")]
    [InlineData("nothing like it")]
    [InlineData("")]
    public async Task SimilarWordsWithoutTheExtension_FailWhateverIsTyped(string typed) {
        await using var db = NewSession();
        await AddAsync(db, "Koch Bäckerei");

        var search = () => SearchAsync(db, typed, Similar);

        (await search.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*pg_trgm*");
    }

    [Fact]
    public async Task ASearchWithoutTheFunction_NamesTheRegistration() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var host = await fixture.MigratedAsync(static _ => { }, search: false);
        await using var bare = new SqlSession(host.GetRequiredService<ISqlDatabase>());

        var search = () => bare.SearchPageAsync("koch", $"'koch'", s =>
            $"SELECT gen_random_uuid() AS id, '' AS number, '' AS name, {s.Position} AS position WHERE {s.Matches}",
            new SearchRequest(), Sort, cancellationToken: Ct);

        (await search.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddElarionPostgreSqlSearch()*");
    }

    [Fact]
    public async Task ASessionOnSqlite_IsRefusedByName() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await using var db = connection.AsSqlSession();

        var search = () => db.SearchPageAsync("koch", $"search", s => $"SELECT 1 WHERE {s.Matches}", new SearchRequest(), Sort,
            cancellationToken: Ct);

        (await search.Should().ThrowAsync<NotSupportedException>()).WithMessage("*needs PostgreSQL*Sqlite*");
    }

    private sealed class InTenant(Guid tenant) : ITenantContext {
        public string? TenantId => tenant.ToString();

        public bool IsSystemScope => false;

        public IDisposable SystemScope() {
            throw new NotSupportedException();
        }

        public IDisposable Scope(string tenantId) {
            throw new NotSupportedException();
        }
    }
}
