using Acme.TimeTracking.Contract;
using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Billing.Application.Modules.Invoicing.Events;
using Billing.Application.Modules.Invoicing.Handlers;
using Elarion.Abstractions.Paging;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The application's side of the TimeTracking packaged module (spec 0046): the Clients module supplies the clients as
/// booking targets through the module's required port, a booking against a client is announced through the outbox
/// because Invoicing consumes it, and Invoicing keeps the booked time as the client's unbilled time until an invoice
/// bills it. Against real
/// PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TimeTrackingAdoptionTests(BillingHost host) : IClassFixture<BillingHost> {
    private static readonly DateOnly Monday = new(2026, 12, 7);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheClients_AreTheBookingTargets_OfTheirOwnAccountOnly() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var acme = await CreateClientAsync(scope, "Acme Corporation", "acme@example.com");
        await CreateClientAsync(scope, "Brick Works", "brick@example.com");

        var targets = scope.GetRequiredService<IBookingTargets>();
        var found = await targets.SearchAsync("ac", 20, Ct);
        var byId = await targets.FindAsync(acme.ToString(), Ct);
        var notAnId = await targets.FindAsync("not-a-guid", Ct);

        found.Should().Equal(new BookingTarget(acme.ToString(), "Acme Corporation"));
        byId.Should().Be(new BookingTarget(acme.ToString(), "Acme Corporation"));
        notAnId.Should().BeNull();
    }

    [Fact]
    public async Task AnotherAccountsClient_CannotBeBookedAgainst() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var theirs = Guid.CreateVersion7();
        await scope.GetRequiredService<ISqlSession>().InsertAsync(new Client {
            Id = theirs, OwnerId = "other-admin", Number = "C-000001", Name = "Acme Corporation",
            Email = "acme@example.com", CreatedAt = DateTimeOffset.UtcNow
        }, Ct);

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = theirs.ToString(), Day = Monday, Minutes = 30 }, Ct);

        booked.Error.Code.Should().Be("time_tracking.target_unknown");
    }

    [Fact]
    public async Task BookingAgainstAClient_IsListed_AndAnnouncedThroughTheOutbox() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var acme = await CreateClientAsync(scope, "Acme Corporation", "acme@example.com");

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = acme.ToString(), Day = Monday, Minutes = 90, Note = "Kick-off" }, Ct);
        var listed = await scope.SendAsync<ListTimeEntriesQuery, OffsetPage<TimeEntry>>(new ListTimeEntriesQuery(), Ct);
        var announced = await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>(
            $"SELECT count(*) FROM elarion_outbox_messages WHERE event_type = {typeof(TimeBooked).FullName}", Ct);

        booked.IsSuccess.Should().BeTrue();
        listed.Value.Items.Should().ContainSingle().Which.TargetName.Should().Be("Acme Corporation");
        announced.Should().Be(1, "Invoicing consumes TimeBooked, so the booking writes it to the outbox");
    }

    [Fact]
    public async Task BookedTime_IsTheClientsUnbilledTime_OnceEvenWhenDeliveredTwice() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var acme = await CreateClientAsync(scope, "Acme Corporation", "acme@example.com");
        var consumer = ActivatorUtilities.CreateInstance<BookedTimeConsumer>(scope.Services);
        var booked = new TimeBooked(EntryId: 41, Person: "test-admin", acme.ToString(), Monday, Minutes: 90);

        await consumer.HandleAsync(booked, Ct);
        await consumer.HandleAsync(booked, Ct);
        await consumer.HandleAsync(booked with { EntryId = 42, Minutes = 30 }, Ct);
        var unbilled = await scope.SendAsync<GetUnbilledTime.Query, GetUnbilledTime.Response>(
            new GetUnbilledTime.Query { ClientId = acme }, Ct);

        unbilled.Value.Minutes.Should().Be(120);
    }

    [Fact]
    public async Task AnInvoice_BillsTheClientsUnbilledTime_OnceAndOnlyThatClients() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var acme = await CreateClientAsync(scope, "Acme Corporation", "acme@example.com");
        var brick = await CreateClientAsync(scope, "Brick Works", "brick@example.com");
        var consumer = ActivatorUtilities.CreateInstance<BookedTimeConsumer>(scope.Services);
        await consumer.HandleAsync(new TimeBooked(51, "test-admin", acme.ToString(), Monday, 90), Ct);
        await consumer.HandleAsync(new TimeBooked(52, "test-admin", brick.ToString(), Monday, 45), Ct);

        await CreateInvoiceAsync(scope, acme);
        var afterInvoice = await UnbilledMinutesAsync(scope, acme);
        // A redelivered event of billed time writes nothing, so it is not unbilled again.
        await consumer.HandleAsync(new TimeBooked(51, "test-admin", acme.ToString(), Monday, 90), Ct);
        await consumer.HandleAsync(new TimeBooked(53, "test-admin", acme.ToString(), Monday, 15), Ct);
        var afterMoreTime = await UnbilledMinutesAsync(scope, acme);
        await CreateInvoiceAsync(scope, acme);

        afterInvoice.Should().Be(0);
        afterMoreTime.Should().Be(15);
        (await UnbilledMinutesAsync(scope, acme)).Should().Be(0);
        (await UnbilledMinutesAsync(scope, brick)).Should().Be(45);
    }

    [Fact]
    public async Task ATargetThatIsNoClientId_IsIgnoredByInvoicing() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var consumer = ActivatorUtilities.CreateInstance<BookedTimeConsumer>(scope.Services);

        var handled = await consumer.HandleAsync(new TimeBooked(43, "test-admin", "project-7", Monday, 30), Ct);

        handled.IsSuccess.Should().BeTrue();
    }

    private static async Task CreateInvoiceAsync(Elarion.Testing.Sql.ElarionTestScope scope, Guid clientId) {
        var created = await scope.SendAsync<CreateInvoice.Command, CreateInvoice.Response>(
            new CreateInvoice.Command { ClientId = clientId, AmountCents = 1999, Currency = "EUR", DueDate = Monday.AddDays(30) },
            Ct);
        created.IsSuccess.Should().BeTrue();
    }

    private static async Task<int> UnbilledMinutesAsync(Elarion.Testing.Sql.ElarionTestScope scope, Guid clientId) {
        var unbilled = await scope.SendAsync<GetUnbilledTime.Query, GetUnbilledTime.Response>(
            new GetUnbilledTime.Query { ClientId = clientId }, Ct);
        return unbilled.Value.Minutes;
    }

    private static async Task<Guid> CreateClientAsync(Elarion.Testing.Sql.ElarionTestScope scope, string name,
        string email) {
        var created = await scope.SendAsync<CreateClient.Command, CreateClient.Response>(
            new CreateClient.Command { Name = name, Email = email }, Ct);
        created.IsSuccess.Should().BeTrue();
        return created.Value.Id;
    }
}
