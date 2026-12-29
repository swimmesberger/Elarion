using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.Auditing.PostgreSql;
using Elarion.Auditing.PostgreSql.Operations;
using Elarion.Sql;
using Elarion.Testing;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;
using AuditTrailSets = Elarion.Auditing.PostgreSql.ElarionPermissionSets.AuditTrail;

namespace Elarion.Tests.Auditing;

/// <summary>
/// Reading the audit trail (spec 0164): the operations of the module AuditTrail as their package generates them, and
/// <see cref="IAuditTrailReader"/> under them, on PostgreSQL.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuditTrailReadingTests(AuditTrailFixture fixture) : IClassFixture<AuditTrailFixture> {
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 22, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(static i => (byte)i)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- What happened to this record ------------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR009_FR010_ARecordsEntries_AreFoundNewestFirst_WhateverTheirAge_WithThoseThatNameItAsParent() {
        await using var host = await HostAsync();
        await SeedAsync(host,
            Entry("invoices.create", "invoices", "42", Now.AddYears(-3)),
            Entry("invoices.update", "invoices", "42", Now.AddMonths(-2)),
            Entry("lines.delete", "lines", "7", Now.AddDays(-1)) with { ParentResourceType = "invoices", ParentResourceId = "42" },
            Entry("invoices.send", "invoices", "42", Now.AddHours(-1)) with { ParentResourceType = "invoices", ParentResourceId = "42" },
            Entry("invoices.update", "invoices", "43", Now),
            Entry("orders.update", "orders", "42", Now));

        var page = await ListAsync(host, new AuditTrailFilter { Resource = "invoices", ResourceId = "42" });

        Actions(page).Should().Equal("invoices.send", "lines.delete", "invoices.update", "invoices.create");
        page.From.Should().BeNull("a record's history is read to its beginning");
        page.HasNext.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0164_FR014_FR015_TheListSaysHowManyFieldsChanged_AndOnlyTheEntryHoldsTheValues() {
        await using var host = await HostAsync();
        await SeedAsync(host, Entry("invoices.update", "invoices", "42", Now) with {
            CorrelationId = "0af7651916cd43dd8448eb211c80319c",
            Changes = [
                new AuditChange { Entity = "Invoice", Property = "Total", OldValue = "secret-10", NewValue = "secret-12", Kind = AuditChangeKind.Modified },
                new AuditChange { Entity = "Invoice", Property = "Note", NewValue = "zero\0character", Kind = AuditChangeKind.Modified }
            ],
            Details = new Dictionary<string, string> { ["reason"] = "secret-reason" }
        });

        var item = (await ListAsync(host, null)).Items.Should().ContainSingle().Subject;
        item.ChangeCount.Should().Be(2);
        item.ToString().Should().NotContain("secret");

        var entry = (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = item.Id })).Value;
        entry.Item.Should().Be(item);
        entry.Changes.Select(static c => (c.Property, c.OldValue, c.NewValue)).Should()
            .Equal(("Total", "secret-10", "secret-12"), ("Note", null, "zero\0character"));
        entry.Details.Should().Contain("reason", "secret-reason");
        entry.Item.TraceId.Should().Be("0af7651916cd43dd8448eb211c80319c");
        entry.Unreadable.Should().BeFalse();

        // The stored text is what a seal covers and what the statements of applications read, so its form stays.
        (await host.ScalarAsync<string>("SELECT changes FROM elarion_audit_log")).Should()
            .Contain("\"property\":\"Total\",\"oldValue\":\"secret-10\",\"newValue\":\"secret-12\",\"kind\":1");
    }

    [Fact]
    public async Task Spec0164_FR015_AnEntryWhoseTextIsNoJsonAnyMore_KeepsItsText_AndTheListGoesOn() {
        await using var host = await HostAsync();
        await SeedAsync(host, Entry("invoices.update", "invoices", "1", Now), Entry("invoices.update", "invoices", "2", Now.AddSeconds(1)));
        await ExecuteAsync(host, "UPDATE elarion_audit_log SET changes = '[{broken', details = 'gone' WHERE resource_id = '1'");

        var page = await ListAsync(host, null);

        page.Items.Select(static item => item.ChangeCount).Should().Equal(0, 0);
        var entry = (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = page.Items[1].Id })).Value;
        entry.Unreadable.Should().BeTrue();
        entry.Details.Should().Contain("unreadable.changes", "[{broken").And.Contain("unreadable.details", "gone");
    }

    // ---- What did this person do -----------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0164_FR016_PagesOfAPerson_NeitherRepeatNorSkip_WhileEntriesAreWritten(bool byRecord) {
        await using var host = await HostAsync();
        // Many share a moment, so the id decides among them; a record's entries come from two branches.
        await SeedAsync(host, [
            .. Enumerable.Range(0, 95).Select(i => byRecord && i % 3 == 0
                ? Entry("lines.update", "lines", $"{i}", Now.AddMinutes(-i / 10)) with { ParentResourceType = "invoices", ParentResourceId = "42" }
                : Entry("invoices.update", "invoices", "42", Now.AddMinutes(-i / 10)))
        ]);
        var filter = byRecord
            ? new AuditTrailFilter { Resource = "invoices", ResourceId = "42" }
            : new AuditTrailFilter { UserId = "anna" };
        var expected = (await ListAsync(host, filter, size: 100)).Items.Select(static item => item.Id).ToList();
        expected.Should().HaveCount(95).And.OnlyHaveUniqueItems();

        List<Guid> forward = [];
        List<AuditTrailPage> pages = [];
        string? after = null;
        do {
            var page = await ListAsync(host, filter, after, size: 10);
            pages.Add(page);
            forward.AddRange(page.Items.Select(static item => item.Id));
            after = page.HasNext ? page.EndCursor : null;
            await SeedAsync(host, Entry("invoices.update", "invoices", "42", Now.AddMinutes(1)));
        } while (after is not null);

        forward.Should().Equal(expected);
        pages[0].HasPrevious.Should().BeFalse();
        var back = await ListAsync(host, filter, before: pages[2].StartCursor, size: 10);
        back.Items.Select(static item => item.Id).Should().Equal(pages[1].Items.Select(static item => item.Id));
        (back.HasPrevious, back.HasNext).Should().Be((true, true));
    }

    [Fact]
    public async Task Spec0164_FR009_ThePartsOfAFilter_NarrowEachOther() {
        await using var host = await HostAsync();
        await SeedAsync(host,
            Entry("invoices.send", "invoices", "1", Now),
            Entry("invoices.send", "invoices", "2", Now) with { Outcome = AuditOutcome.Denied, ErrorKind = "Forbidden" },
            Entry("invoices.send", "invoices", "3", Now) with { Outcome = AuditOutcome.Denied, UserId = "bert" });

        var page = await ListAsync(host, new AuditTrailFilter { UserId = "anna", Outcome = AuditOutcome.Denied });

        var item = page.Items.Should().ContainSingle().Subject;
        (item.ResourceId, item.Outcome, item.ErrorKind).Should().Be(("2", AuditOutcome.Denied, "Forbidden"));
        (await ListAsync(host, new AuditTrailFilter { Resource = "invoices" })).Items.Should().HaveCount(3);
    }

    [Fact]
    public async Task Spec0164_FR033_AnEntryNamesThePerson_WhereTheHostHasAPeopleDirectoryThatKnowsThem() {
        await using var host = await HostAsync(configure: static services => {
            var people = new InMemoryPeopleDirectory();
            people.AddPerson("anna", "Anna Adler");
            services.AddSingleton<IPeopleDirectory>(people);
        });
        await SeedAsync(host, Entry("a.b", "a", "1", Now), Entry("a.b", "a", "2", Now.AddSeconds(-1)) with { UserId = "gone" },
            Entry("a.b", "a", "3", Now.AddSeconds(-2)) with { UserId = null });

        var page = await ListAsync(host, null);

        page.Items.Select(static item => (item.UserId, item.UserName)).Should().Equal(("anna", "Anna Adler"), ("gone", null), (null, null));
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = page.Items[0].Id })).Value.Item.UserName
            .Should().Be("Anna Adler");
    }

    // ---- What happened yesterday evening ---------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR009_ATime_HoldsItsBeginningAndNotItsEnd() {
        await using var host = await HostAsync();
        var evening = Now.AddDays(-1);
        await SeedAsync(host, Entry("a.b", "a", "early", evening.AddTicks(-10)), Entry("a.b", "a", "first", evening),
            Entry("a.b", "a", "last", evening.AddHours(5).AddTicks(-10)), Entry("a.b", "a", "late", evening.AddHours(5)));

        // Asked in another offset than the column's.
        var page = await ListAsync(host, new AuditTrailFilter {
            From = evening.ToOffset(TimeSpan.FromHours(2)), Before = evening.AddHours(5).ToOffset(TimeSpan.FromHours(-3))
        });

        page.Items.Select(static item => item.ResourceId).Should().Equal("last", "first");
        page.From.Should().Be(evening);
    }

    [Fact]
    public async Task Spec0164_FR012_AListThatNamesNothing_LooksThirtyDaysBack_OnEveryPageFromTheSameTime() {
        var time = new FakeTimeProvider(Now);
        await using var host = await HostAsync(configure: services => services.AddSingleton<TimeProvider>(time));
        await SeedAsync(host, Entry("a.b", "a", "new", Now.AddMinutes(-1)), Entry("a.b", "a", "edge", Now.AddDays(-30)),
            Entry("a.b", "a", "old", Now.AddDays(-30).AddSeconds(-1)));

        var first = await ListAsync(host, new AuditTrailFilter { Action = "a." }, size: 1);
        time.Advance(TimeSpan.FromMinutes(10));
        var second = await ListAsync(host, new AuditTrailFilter { Action = "a." }, first.EndCursor, size: 1);

        first.From.Should().Be(Now.AddDays(-30));
        second.From.Should().Be(first.From, "the entry at the edge existed when the first page was read");
        first.Items.Concat(second.Items).Select(static item => item.ResourceId).Should().Equal("new", "edge");
        second.HasNext.Should().BeFalse();

        // An end without a beginning looks thirty days back from that end, and an index makes the bound needless.
        (await ListAsync(host, new AuditTrailFilter { Before = Now.AddDays(-30) })).Items.Single().ResourceId.Should().Be("old");
        (await ListAsync(host, new AuditTrailFilter { UserId = "anna" })).Items.Should().HaveCount(3);
    }

    [Fact]
    public async Task Spec0164_FR009_ATrace_IsFoundWithoutATime() {
        await using var host = await HostAsync();
        var trace = ActivityTraceId.CreateRandom().ToString();
        await SeedAsync(host, Entry("a.b", "a", "1", Now.AddYears(-1)) with { CorrelationId = trace },
            Entry("jobs.run", "jobs", "2", Now.AddYears(-1).AddMinutes(1)) with { CorrelationId = trace, UserId = null }, Entry("a.b", "a", "3", Now));

        var page = await ListAsync(host, new AuditTrailFilter { TraceId = trace });

        page.Items.Select(static item => item.ResourceId).Should().Equal("2", "1");
    }

    [Theory]
    [InlineData("devices.block", new[] { "devices.block" })]
    [InlineData("devices.", new[] { "devices.keys.add", "devices.block" })]
    [InlineData("devices", new string[0])]
    [InlineData("device_.", new string[0])]
    public async Task Spec0164_FR011_AnAction_IsOneOperation_OrWithADotEveryOneThatBeginsWithIt(string action, string[] expected) {
        await using var host = await HostAsync();
        await SeedAsync(host, Entry("devices.block", "devices", "1", Now), Entry("devices.keys.add", "devices", "1", Now.AddSeconds(1)),
            Entry("devicesOther.block", "devicesOther", "1", Now.AddSeconds(2)));

        Actions(await ListAsync(host, new AuditTrailFilter { Action = action })).Should().Equal(expected);
    }

    // ---- Who may read it, and who did ------------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR008_FR013_EveryReadLeavesAnEntryThatNamesIt_AndTheListLeavesThemOut_AndSaysSo() {
        await using var host = await HostAsync(time: false);
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(host, Entry("invoices.send", "invoices", "42", now.AddMinutes(-1)));
        var first = await ListAsync(host, new AuditTrailFilter { UserId = "anna" }, user: "auditor");
        await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = first.Items[0].Id }, user: "auditor");
        await ExportAsync(host, new ExportAuditTrail { From = now.AddDays(-1), Before = now.AddDays(1), Resource = "invoices" }, user: "auditor");
        await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), user: "auditor");

        var page = await ListAsync(host, null, user: "auditor");
        Actions(page).Should().Equal("invoices.send");
        page.ReadsLeftOut.Should().BeTrue();

        var reads = await ListAsync(host, new AuditTrailFilter { UserId = "auditor", IncludeReads = true }, user: "other");
        reads.ReadsLeftOut.Should().BeFalse();
        Actions(reads).Should().Equal("auditTrail.list", "auditTrail.export", "auditTrail.get", "auditTrail.list");
        reads.Items.Should().OnlyContain(static item => item.Resource == "auditTrail" && item.Outcome == AuditOutcome.Succeeded);
        reads.Items[2].ResourceId.Should().Be(first.Items[0].Id.ToString());
        (await DetailsAsync(host, reads.Items[3].Id)).Should().Equal(new Dictionary<string, string> { ["userId"] = "anna" });
        (await DetailsAsync(host, reads.Items[1].Id)).Keys.Should().BeEquivalentTo("resource", "from", "before");
        Actions(await ListAsync(host, new AuditTrailFilter { Action = "auditTrail." })).Should().HaveCountGreaterThan(4);
        (await ListAsync(host, new AuditTrailFilter { Resource = "auditTrail" })).ReadsLeftOut.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0164_FR005_WithoutAGrant_EveryOperationIsRefused_AndTheRefusalIsAnEntryNobodyHides() {
        await using var host = await HostAsync(grants: static options => options.Grant("support", AuditTrailModule.List)
            .Grant("reader", AuditTrailSets.Read).Grant("auditor", AuditTrailSets.Operate), time: false);
        var id = Guid.CreateVersion7();
        var export = new ExportAuditTrail { From = Now.AddDays(-1), Before = Now };

        (await CallAsync<ListAuditTrail, AuditTrailPage>(host, new ListAuditTrail(), "north", user: "nobody")).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), "north", user: "nobody")).Error.Kind
            .Should().Be(ErrorKind.Forbidden);
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = id }, "north", user: "sue", roles: ["support"])).Error.Kind
            .Should().Be(ErrorKind.Forbidden);
        (await CallAsync<ExportAuditTrail, ElarionStreamedFile>(host, export, "north", user: "rita", roles: ["reader"])).Error.Kind
            .Should().Be(ErrorKind.Forbidden);
        (await CallAsync<ExportAuditTrail, ElarionStreamedFile>(host, export, "north", user: "olga", roles: ["auditor"])).IsSuccess.Should().BeTrue();

        var page = await ListAsync(host, null, tenant: "north", user: "sue", roles: ["support"]);
        page.Items.Select(static item => (item.Action, item.UserId, item.Outcome)).Should().Equal(
            ("auditTrail.export", "rita", AuditOutcome.Denied), ("auditTrail.get", "sue", AuditOutcome.Denied),
            ("auditTrail.list", "nobody", AuditOutcome.Denied));
    }

    [Fact]
    public async Task Spec0164_FR024_FR025_AnApplicationsOwnHistory_ReadsThroughTheReader_WithoutAPermissionOrAnEntry() {
        await using var host = await HostAsync(grants: static _ => { });
        await SeedAsync(host, Entry("invoices.send", "invoices", "42", Now) with { TenantId = "north" },
            Entry("invoices.send", "invoices", "42", Now) with { TenantId = "south" });
        await using var scope = host.CreateScope();
        using var _ = scope.Get<ITenantContext>().Scope("north");

        var page = await scope.Get<IAuditTrailReader>()
            .ListAsync(new AuditTrailFilter { Resource = "invoices", ResourceId = "42" }, new KeysetPageRequest(), Ct);

        page.Value.Items.Should().ContainSingle();
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_log")).Should().Be(2);
    }

    [Fact]
    public async Task Spec0164_FR023_FR024_TheReader_ReadsEveryTenantInTheSystemScopeOnly_AndNothingInNoTenant() {
        await using var host = await HostAsync();
        await SeedAsync(host, Entry("a.b", "a", "1", Now) with { TenantId = "north" }, Entry("a.b", "a", "1", Now) with { TenantId = "south" });
        await using var scope = host.CreateScope();
        var trail = scope.Get<IAuditTrailReader>();
        // The caller holds every permission: the reader asks for none, so it does not take one for a declaration.
        scope.Get<Caller>().Become("anna", []);
        var reads = new Func<Task>[] {
            async () => await trail.ListAsync(new AuditTrailFilter(), new KeysetPageRequest(), Ct),
            async () => await trail.FindAsync(Guid.CreateVersion7(), Ct),
            async () => await trail.ReadAsync(new AuditTrailFilter(), Ct).ToListAsync(Ct)
        };

        foreach (var read in reads) (await read.Should().ThrowAsync<TenantScopeViolationException>()).WithMessage("*SystemScope*");
        (await trail.StatusAsync(Ct)).Extent.Should().BeNull();

        using var _ = scope.Get<ITenantContext>().SystemScope();
        (await trail.ReadAsync(new AuditTrailFilter(), Ct).ToListAsync(Ct)).Should().HaveCount(2);
        (await trail.StatusAsync(Ct)).Extent.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0164_FR023_AHostWithoutTenants_HasOneTrail_AndAsksForNoFurtherPermission() {
        await using var host = await HostAsync(grants: static options => options.Grant("auditor", AuditTrailSets.Operate), tenants: false);
        await SeedAsync(host, Entry("a.b", "a", "1", Now));
        string[] roles = ["auditor"];

        var item = (await ListAsync(host, null, roles: roles)).Items.Should().ContainSingle().Subject;
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = item.Id }, roles: roles)).IsSuccess.Should().BeTrue();
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), roles: roles)).Value.Extent.Should().NotBeNull();
        Lines(await ExportAsync(host, new ExportAuditTrail { From = Now.AddDays(-1), Before = Now.AddDays(1), Resource = "a" }, roles: roles))
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task Spec0164_FR009_AFilterThatContradictsItself_AndAForeignCursor_AreRefused() {
        await using var host = await HostAsync();
        async Task<string?> RefusalAsync(ListAuditTrail query) {
            var result = await CallAsync<ListAuditTrail, AuditTrailPage>(host, query);
            result.Error.Kind.Should().Be(ErrorKind.Validation);
            return result.Error.Code;
        }

        (await RefusalAsync(new ListAuditTrail { Filter = new AuditTrailFilter { ResourceId = "42" } })).Should().Be(AuditTrailErrors.InvalidFilter);
        (await RefusalAsync(new ListAuditTrail { Filter = new AuditTrailFilter { From = Now, Before = Now } })).Should().Be(AuditTrailErrors.InvalidFilter);
        (await RefusalAsync(new ListAuditTrail { After = "nonsense" })).Should().Be(AuditTrailErrors.MalformedCursor);
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = Guid.CreateVersion7() })).Error.Code
            .Should().Be(AuditTrailErrors.NotFound);
    }

    // ---- Tenants ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR022_FR023_OnASharedStore_ATenantSeesItsEntriesAlone_AndWhoMayReadAllTenantsSeesAll() {
        await using var host = await HostAsync(time: false);
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(host, Entry("a.b", "a", "1", now.AddSeconds(-3)) with { TenantId = "north" },
            Entry("a.b", "a", "1", now.AddSeconds(-2)) with { TenantId = "south" }, Entry("a.b", "a", "1", now.AddSeconds(-1)));
        var record = new AuditTrailFilter { Resource = "a", ResourceId = "1" };

        var north = await ListAsync(host, record, tenant: "north");
        north.Items.Should().ContainSingle().Which.TenantId.Should().Be("north");
        (await ListAsync(host, null, tenant: "north")).Items.Should().ContainSingle();
        var all = await ListAsync(host, record);
        all.Items.Select(static item => item.TenantId).Should().Equal(null, "south", "north");
        (await ListAsync(host, record, tenant: "north", systemScope: true)).Items.Should().HaveCount(3);

        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = all.Items[1].Id }, tenant: "north")).Error.Kind
            .Should().Be(ErrorKind.NotFound);
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = all.Items[0].Id }, tenant: "north")).Error.Kind
            .Should().Be(ErrorKind.NotFound, "an entry from before the trail kept the tenant is nobody's");
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = all.Items[2].Id }, tenant: "north")).IsSuccess
            .Should().BeTrue();
        var file = await ExportAsync(host, new ExportAuditTrail { From = now.AddDays(-1), Before = now, Resource = "a" }, tenant: "north");
        Lines(file).Should().HaveCount(2).And.Subject.Last().Should().Contain(",north,");
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), tenant: "north")).Value.Extent
            .Should().BeNull("the numbers are those of every tenant");
    }

    [Fact]
    public async Task Spec0164_FR023_ACallerInNoTenant_ReadsNothingWithoutThePermissionForAllTenants_AndTheAttemptIsAnEntry() {
        await using var host = await HostAsync(grants: static options => options.Grant("auditor", AuditTrailSets.Operate)
            .Grant("application", AuditTrailSets.Operate, AuditTrailModule.AllTenants), time: false);
        var now = DateTimeOffset.UtcNow;
        await SeedAsync(host, Entry("a.b", "a", "1", now.AddSeconds(-3)) with { TenantId = "north" },
            Entry("a.b", "a", "1", now.AddSeconds(-2)) with { TenantId = "south" }, Entry("a.b", "a", "1", now.AddSeconds(-1)));
        string[] auditor = ["auditor"], application = ["application"];
        var record = new AuditTrailFilter { Resource = "a", ResourceId = "1" };
        var export = new ExportAuditTrail { From = now.AddDays(-1), Before = now, Resource = "a" };

        // Every kind of person without a tenant is the same here: no claim, two of them, or work for the whole application.
        var all = await ListAsync(host, record, user: "olga", roles: application);
        all.Items.Select(static item => item.TenantId).Should().Equal(null, "south", "north");
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = all.Items[1].Id }, user: "olga", roles: application))
            .IsSuccess.Should().BeTrue();
        Lines(await ExportAsync(host, export, user: "olga", roles: application)).Should().HaveCount(4);
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), user: "olga", roles: application))
            .Value.Extent.Should().NotBeNull();

        AppError[] refused = [
            (await CallAsync<ListAuditTrail, AuditTrailPage>(host, new ListAuditTrail { Filter = record }, user: "rita", roles: auditor)).Error,
            (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, new GetAuditEntry { Id = all.Items[1].Id }, user: "rita", roles: auditor)).Error,
            (await CallAsync<ExportAuditTrail, ElarionStreamedFile>(host, export, user: "rita", roles: auditor)).Error
        ];
        refused.Should().OnlyContain(static error => error.Kind == ErrorKind.Forbidden && error.Code == AuditTrailErrors.TenantRequired);
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus(), user: "rita", roles: auditor))
            .Value.Extent.Should().BeNull("the numbers are those of every tenant");
        (await ListAsync(host, new AuditTrailFilter { UserId = "rita" }, user: "olga", roles: application)).Items
            .Select(static item => (item.Action, item.Outcome)).Should().Equal(("auditTrail.export", AuditOutcome.Denied),
                ("auditTrail.get", AuditOutcome.Denied), ("auditTrail.list", AuditOutcome.Denied));

        // In a tenant the permission changes nothing, in either direction.
        (await ListAsync(host, record, tenant: "north", user: "rita", roles: auditor)).Items.Should().ContainSingle();
        (await ListAsync(host, record, tenant: "north", user: "olga", roles: application)).Items.Should().ContainSingle();
        (await CallAsync<ListAuditTrail, AuditTrailPage>(host, new ListAuditTrail(), user: "al", roles: ["nothing"])).Error.Code
            .Should().NotBe(AuditTrailErrors.TenantRequired, "the operation's own permission comes first");
    }

    // ---- Whether it can be trusted ---------------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR017_AnEntry_SaysWhetherItsSealHolds() {
        await using var host = await HostAsync(sealed_: true);
        await SeedAsync(host, Entry("a.b", "a", "1", Now), Entry("a.b", "a", "2", Now.AddSeconds(1)));
        var ids = (await ListAsync(host, null)).Items.Select(static item => item.Id).ToArray();

        (await SealAsync(host, ids[0])).State.Should().Be(AuditSealState.Waiting);
        await SealNowAsync(host);
        var seal = await SealAsync(host, ids[0]);
        (seal.State, seal.Number, seal.TenantNotCovered).Should().Be((AuditSealState.Holds, 1L, false));
        seal.SealedAt.Should().NotBeNull();

        // The other entry of the same seal was changed, so nothing the seal covers can be told apart from a change.
        await ExecuteAsync(host, "UPDATE elarion_audit_log SET user_id = 'somebody' WHERE resource_id = '1'");
        (await SealAsync(host, ids[0])).State.Should().Be(AuditSealState.Broken);
        await ExecuteAsync(host, "UPDATE elarion_audit_log SET user_id = 'anna' WHERE resource_id = '1'");
        (await SealAsync(host, ids[0])).State.Should().Be(AuditSealState.Holds);

        // The seal itself: forged, and gone.
        await ExecuteAsync(host, "UPDATE elarion_audit_seals SET sealed_at_utc = sealed_at_utc - interval '1 day'");
        (await SealAsync(host, ids[0])).State.Should().Be(AuditSealState.Broken);
        await ExecuteAsync(host, "DELETE FROM elarion_audit_seals");
        (await SealAsync(host, ids[0])).State.Should().Be(AuditSealState.Broken);
    }

    [Fact]
    public async Task Spec0164_FR018_TheStatus_SaysWhetherTheTrailIsSealed_AndHowFarItReaches() {
        await using var bare = await HostAsync();
        var empty = (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(bare, new GetAuditTrailStatus())).Value;
        empty.Should().BeEquivalentTo(new AuditTrailStatus { Sealed = false, Extent = new AuditTrailExtent() });
        await SeedAsync(bare, Entry("a.b", "a", "1", Now));
        (await SealAsync(bare, (await ListAsync(bare, null)).Items[0].Id)).State.Should().Be(AuditSealState.NotSealed);

        await using var host = await HostAsync(sealed_: true, configure: static services => services.AddSingleton(
            new AuditRetentionOptions { RetainFor = TimeSpan.FromDays(400) }));
        await SeedAsync(host, Entry("a.b", "a", "1", Now.AddDays(-9)));
        await SealNowAsync(host);
        await SeedAsync(host, Entry("a.b", "a", "2", Now.AddMinutes(-2)), Entry("a.b", "a", "3", Now.AddMinutes(-1)));

        var status = (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, new GetAuditTrailStatus())).Value;

        (status.Sealed, status.RetainFor).Should().Be((true, TimeSpan.FromDays(400)));
        var extent = status.Extent!;
        (extent.OldestAt, extent.NewestSeal, extent.Waiting, extent.OldestWaitingAt).Should().Be((Now.AddDays(-9), 1L, 2L, Now.AddMinutes(-2)));
        extent.NewestSealAt.Should().NotBeNull();
    }

    // ---- An auditor takes a range away -----------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_FR019_FR021_AnExport_IsOneFileOldestFirst_WithTheChanges_AndNothingRunsAsAFormula() {
        await using var host = await HostAsync();
        await SeedAsync(host,
            Entry("invoices.update", "invoices", "=1+1", Now.AddMinutes(-1)) with {
                Changes = [new AuditChange { Entity = "Invoice", Property = "Note", OldValue = "a \"quoted\", old", NewValue = "=HYPERLINK(1)", Kind = AuditChangeKind.Modified }],
                Details = new Dictionary<string, string> { ["grund"] = "Übertrag" }
            },
            Entry("auditTrail.list", "auditTrail", "x", Now.AddMinutes(-2)) with { UserId = "@evil\"x" },
            Entry("invoices.create", "invoices", "1", Now.AddMinutes(-3)), Entry("invoices.create", "invoices", "0", Now));

        var bytes = await ExportAsync(host, new ExportAuditTrail { From = Now.AddDays(-1), Before = Now });

        bytes.AsSpan(0, 3).SequenceEqual(Encoding.UTF8.Preamble).Should().BeTrue("a spreadsheet reads letters wrong without it");
        var lines = Lines(bytes);
        lines.Should().HaveCount(4);
        lines[0].Should().StartWith("id,occurred_at,action,module,user_id,").And.EndWith(",changes,details");
        lines[1].Should().Contain(",2026-12-28T21:57:00.0000000Z,invoices.create,");
        lines[2].Should().Contain(",auditTrail.list,").And.Contain(",\"'@evil\"\"x\",", "a file leaves nothing out");
        lines[3].Should().Contain(",\"'=1+1\",").And.EndWith(
            """"""
            ,,"[{""entity"":""Invoice"",""property"":""Note"",""oldValue"":""a \""quoted\"", old"",""newValue"":""=HYPERLINK(1)"",""kind"":""Modified""}]","{""grund"":""Übertrag""}"
            """""");
    }

    [Fact]
    public async Task Spec0164_FR021_NothingRunsAsAFormula_InASpreadsheetThatSplitsElsewhere_AndTheFileHoldsTheSame() {
        await using var host = await HostAsync();
        const string text = "x;=1+1;\"=2+2&\"\"\n=3+3\t=4+4\r\n@x";
        await SeedAsync(host, Entry("invoices.update", "invoices", text, Now.AddMinutes(-1)) with {
            Changes = [new AuditChange { Entity = "Invoice", Property = "Note", OldValue = "Bob;=HYPERLINK(1);x", NewValue = text, Kind = AuditChangeKind.Modified }],
            Details = new Dictionary<string, string> { ["filter;=5+5"] = "\\;=6+6" }
        });

        var file = Encoding.UTF8.GetString((await ExportAsync(host, new ExportAuditTrail { From = Now.AddDays(-1), Before = Now }))[3..]);

        foreach (var separator in (char[])[',', ';', '\t'])
            Cells(file, separator).SelectMany(static row => row).Where(static cell => cell.Length > 0 && "=+-@\t\r".Contains(cell[0]))
                .Should().BeEmpty($"a spreadsheet may split at {(int)separator}");
        var row = Cells(file, ',')[1];
        row.Should().HaveCount(15);
        row[7].Replace("'", "").Should().Be(text, "the guard is the only thing added");
        JsonDocument.Parse(row[13]).RootElement[0].GetProperty("newValue").GetString().Should().Be(text);
        JsonDocument.Parse(row[13]).RootElement[0].GetProperty("oldValue").GetString().Should().Be("Bob;=HYPERLINK(1);x");
        JsonDocument.Parse(row[14]).RootElement.GetProperty("filter;=5+5").GetString().Should().Be("\\;=6+6");
    }

    // As a spreadsheet reads a file: a quote opens a quoted part only at the start of a cell, and what follows its end is text.
    private static List<List<string>> Cells(string file, char separator) {
        var rows = new List<List<string>> { new() };
        var cell = new StringBuilder();
        var (quoted, start) = (false, true);
        for (var i = 0; i < file.Length; i++) {
            var letter = file[i];
            if (quoted) {
                if (letter != '"') cell.Append(letter);
                else if (i + 1 < file.Length && file[i + 1] == '"') cell.Append(file[++i]);
                else quoted = false;
            }
            else if (letter == '"' && start) (quoted, start) = (true, false);
            else if (letter == separator || letter is '\n' or '\r') {
                rows[^1].Add(cell.ToString());
                cell.Clear();
                start = true;
                if (letter == separator) continue;
                if (letter == '\r' && i + 1 < file.Length && file[i + 1] == '\n') i++;
                rows.Add([]);
            }
            else {
                cell.Append(letter);
                start = false;
            }
        }

        return rows;
    }

    [Fact]
    public async Task Spec0164_FR019_AnExportWithoutATimeRange_OrWithTooLongAOne_IsRefused_AndRecorded() {
        await using var host = await HostAsync(time: false);
        async Task<AppError> RefusalAsync(ExportAuditTrail query) {
            return (await CallAsync<ExportAuditTrail, ElarionStreamedFile>(host, query)).Error;
        }

        (await RefusalAsync(new ExportAuditTrail { From = Now })).Message.Should().Contain("needs a time range");
        (await RefusalAsync(new ExportAuditTrail { From = Now.AddDays(-367), Before = Now })).Message.Should().Contain("at most 366 days");
        (await RefusalAsync(new ExportAuditTrail { From = Now, Before = Now })).Code.Should().Be(AuditTrailErrors.InvalidRange);
        (await RefusalAsync(new ExportAuditTrail { From = Now.AddDays(-1), Before = Now, ResourceId = "1" })).Code
            .Should().Be(AuditTrailErrors.InvalidFilter);
        (await ListAsync(host, new AuditTrailFilter { Action = AuditTrailModule.Export, Outcome = AuditOutcome.Failed })).Items.Should().HaveCount(4);
    }

    [Fact]
    public async Task Spec0164_FR020_AnExportThatFailsOnTheWay_ThrowsToTheResponse_WhichIsThenCutOff() {
        await using var host = await HostAsync();
        await SeedAsync(host, [.. Enumerable.Range(0, 500).Select(i => Entry("a.b", "a", $"{i}", Now.AddSeconds(-i - 1)))]);
        var file = (await CallAsync<ExportAuditTrail, ElarionStreamedFile>(host, new ExportAuditTrail { From = Now.AddDays(-1), Before = Now },
            keepScope: true)).Value;

        // Cancelled after some lines were sent, as when the client leaves or the database is lost.
        using var cancelled = new CancellationTokenSource();
        var write = () => file.WriteToAsync(new CancellingStream(cancelled), cancelled.Token);

        await write.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Spec0164_FR020_TheFileIsWrittenWhileTheTrailIsRead() {
        using var body = new MemoryStream();
        var beforeTheEnd = 0L;

        await AuditTrailCsv.WriteAsync(body, EntriesAsync(), Ct);

        (body.Length - beforeTheEnd).Should().BeLessThan(64 * 1024, "only a buffer is kept, however long the trail is");
        body.Length.Should().BeGreaterThan(256 * 1024);

        async IAsyncEnumerable<AuditRecord> EntriesAsync() {
            for (var i = 1; i <= 5000; i++) {
                await Task.Yield();
                yield return Entry("a.b", "a", "1", Now);
            }

            beforeTheEnd = body.Length;
        }
    }

    // ---- What finds it ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0164_SC001_EachQuestion_IsAnsweredByItsIndex() {
        await using var host = await HostAsync();
        await ExecuteAsync(host,
            """
            INSERT INTO elarion_audit_log (id, occurred_at_utc, action, user_id, tenant_id, resource_type, resource_id,
                                           parent_resource_type, parent_resource_id, outcome, correlation_id)
            SELECT gen_random_uuid(), timestamptz '2026-12-28' - i * interval '10 seconds', 'orders.update', 'user-' || i % 500,
                   'tenant-' || i % 200, 'orders', (i % 2000)::text, 'customers', (i % 1000)::text, 'Succeeded', md5(i::text)
            FROM generate_series(1, 60000) i;
            ANALYZE elarion_audit_log;
            """);

        (await PlanAsync(host, new AuditTrailFilter { Resource = "orders", ResourceId = "42" })).Should()
            .Contain("ix_elarion_audit_log_resource").And.Contain("ix_elarion_audit_log_parent").And.NotContain("Seq Scan");
        (await PlanAsync(host, new AuditTrailFilter { UserId = "user-7" })).Should().Contain("ix_elarion_audit_log_user").And.NotContain("Seq Scan");
        (await PlanAsync(host, new AuditTrailFilter { TraceId = "x" })).Should().Contain("ix_elarion_audit_log_trace").And.NotContain("Seq Scan");
        (await PlanAsync(host, new AuditTrailFilter())).Should().Contain("ix_elarion_audit_log_occurred").And.NotContain("Seq Scan");
        (await PlanAsync(host, new AuditTrailFilter(), "tenant-9")).Should().Contain("ix_elarion_audit_log_tenant").And.NotContain("Seq Scan");
        (await PlanAsync(host, new AuditTrailFilter(), "nobody")).Should().Contain("ix_elarion_audit_log_tenant").And.NotContain("Seq Scan");
    }

    // ---- The host --------------------------------------------------------------------------------------------

    private Task<StoreTestHost> HostAsync(Action<IServiceCollection>? configure = null, Action<AuthorizationOptions>? grants = null,
        bool sealed_ = false, bool time = true, bool tenants = true) {
        return fixture.CreateHostAsync(StoreHost.Sql, services => {
            if (time) services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
            if (tenants) services.AddElarionTenantScoping();
            services.AddElarionAuthorization(options => {
                if (grants is null) options.GrantAllToAuthenticated();
                else grants(options);
            });
            services.AddScoped<Caller>();
            services.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<Caller>());
            AuditTrailModuleElarionModuleServices.ConfigureDefaultServices(services);
            if (sealed_) services.AddElarionAuditSealing(static seals => seals.SignWith("first", Key));
            configure?.Invoke(services);
        });
    }

    private static AuditRecord Entry(string action, string resource, string id, DateTimeOffset at) {
        return new AuditRecord {
            Id = Guid.CreateVersion7(), OccurredAt = at, Action = action, Module = action.Split('.')[0], UserId = "anna",
            ResourceType = resource, ResourceId = id, Outcome = AuditOutcome.Succeeded
        };
    }

    private static async Task SeedAsync(StoreTestHost host, params AuditRecord[] records) {
        await using var scope = host.CreateScope();
        var trail = scope.Get<IAuditTrail>();
        foreach (var record in records) await trail.RecordDetachedAsync(record, Ct);
    }

    private static async Task<AuditTrailPage> ListAsync(StoreTestHost host, AuditTrailFilter? filter, string? after = null,
        string? before = null, int size = 20, string? tenant = null, bool systemScope = false, string user = "anna", string[]? roles = null) {
        var page = await CallAsync<ListAuditTrail, AuditTrailPage>(host,
            new ListAuditTrail { Filter = filter, After = after, Before = before, Size = size }, tenant, systemScope, user, roles);
        page.IsSuccess.Should().BeTrue(page.IsSuccess ? null : page.Error.Message);
        return page.Value;
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(StoreTestHost host, TRequest request,
        string? tenant = null, bool systemScope = false, string user = "anna", string[]? roles = null, bool keepScope = false) {
        var scope = host.CreateScope();
        try {
            scope.Get<Caller>().Become(user, roles ?? []);
            using var _1 = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
            using var _2 = systemScope ? scope.Get<ITenantContext>().SystemScope() : null;
            return await scope.Get<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
        }
        finally {
            if (!keepScope) await scope.DisposeAsync();
        }
    }

    private static async Task<byte[]> ExportAsync(StoreTestHost host, ExportAuditTrail query, string? tenant = null, string user = "anna",
        string[]? roles = null) {
        await using var scope = host.CreateScope();
        scope.Get<Caller>().Become(user, roles ?? []);
        using var _ = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        var file = await scope.Get<IOperation<ExportAuditTrail, Result<ElarionStreamedFile>>>().HandleAsync(query, Ct);
        file.IsSuccess.Should().BeTrue();
        file.Value.FileName.Should().MatchRegex(@"^audit-trail-\d{4}-\d\d-\d\d-\d{4}-\d\d-\d\d\.csv$");
        using var body = new MemoryStream();
        await file.Value.WriteToAsync(body, Ct);
        return body.ToArray();
    }

    private static async Task<IReadOnlyDictionary<string, string>> DetailsAsync(StoreTestHost host, Guid id) {
        await using var scope = host.CreateScope();
        using var _ = scope.Get<ITenantContext>().SystemScope();
        return (await scope.Get<IAuditTrailReader>().FindAsync(id, Ct))!.Details;
    }

    private static async Task<AuditTrailSeal> SealAsync(StoreTestHost host, Guid id) {
        await using var scope = host.CreateScope();
        using var _ = scope.Get<ITenantContext>().SystemScope();
        return (await scope.Get<IAuditTrailReader>().FindAsync(id, Ct))!.Seal;
    }

    private static Task SealNowAsync(StoreTestHost host) {
        return host.Services.GetRequiredService<AuditSealer>().SealAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
    }

    private static async Task<string> PlanAsync(StoreTestHost host, AuditTrailFilter filter, string? tenant = null) {
        await using var scope = host.CreateScope();
        var context = scope.Get<ITenantContext>();
        using var _ = tenant is null ? context.SystemScope() : context.Scope(tenant);
        var statement = ((PostgreSqlAuditTrailReader)scope.Get<IAuditTrailReader>()).StatementOf(filter, 51);
        var plan = await scope.Session.QueryValuesAsync<string>(SqlStatement.Verbatim("EXPLAIN ") + statement, Ct);
        return string.Join('\n', plan);
    }

    private static IEnumerable<string> Actions(AuditTrailPage page) {
        return page.Items.Select(static item => item.Action);
    }

    private static string[] Lines(byte[] file) {
        return Encoding.UTF8.GetString(file, 3, file.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task ExecuteAsync(StoreTestHost host, string sql) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The user of a scope, held to the host's grants.</summary>
    private sealed class Caller(IPermissionGrants grants) : ICurrentUser {
        public string UserId { get; private set; } = "";

        public string? Email => null;

        public IReadOnlyList<string> Roles { get; private set; } = [];

        public bool IsAuthenticated { get; private set; }

        public void Become(string user, IReadOnlyList<string> roles) {
            (UserId, Roles, IsAuthenticated) = (user, roles, true);
        }

        public bool IsInRole(string role) {
            return Roles.Contains(role, StringComparer.Ordinal);
        }

        public bool HoldsPermission(string permission) {
            return grants.Holds(this, permission);
        }
    }

    private sealed class CancellingStream(CancellationTokenSource source) : MemoryStream {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
            source.Cancel();
            return base.WriteAsync(buffer, CancellationToken.None);
        }
    }
}
