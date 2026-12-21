using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Handlers;
using Billing.Application.Modules.Invoicing.Jobs;
using Billing.Application.Modules.Invoicing.Objects;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Sql;
using Elarion.Testing.Sql;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The per-client dunning rule is a durable object (<see cref="ClientDunning"/>): the overdue job counts each invoice it
/// flags in the client's object, in the job's own transaction, and the object escalates the client once. Against real
/// PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DunningObjectTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AClientWithThreeOverdueInvoices_IsEscalatedOnce_HoweverOftenTheJobRuns() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        var now = DateTimeOffset.UtcNow;
        var yesterday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        var client = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, Ct);
        for (var i = 1; i <= ClientDunning.EscalationThreshold; i++)
            await TestData.InsertInvoiceAsync(db, client, $"I-00000{i}", InvoiceStatus.Sent, yesterday, now, Ct);

        (await RunOverdueJobAsync(scope)).IsSuccess.Should().BeTrue();
        await TestData.InsertInvoiceAsync(db, client, "I-000009", InvoiceStatus.Sent, yesterday, now, Ct);
        (await RunOverdueJobAsync(scope)).IsSuccess.Should().BeTrue();

        var standing = await scope.SendAsync<GetClientDunning.Query, GetClientDunning.Response>(new GetClientDunning.Query(client), Ct);
        standing.Value.Should().Be(new GetClientDunning.Response(4, Escalated: true, NeedsAttention: false));
        var escalations = await scope.Jobs.EnqueuedAsync<EscalateClient.Command>(Ct);
        escalations.Should().ContainSingle().Which.Command.Should().Be(new EscalateClient.Command(client, 3));
    }

    [Fact]
    public async Task ARunThatRollsBack_LeavesNeitherTheCountNorTheEscalation() {
        host.SkipWhenUnavailable();
        var now = DateTimeOffset.UtcNow;
        var yesterday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        Guid client;
        await using (var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct)) {
            var db = scope.GetRequiredService<ISqlSession>();
            client = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, Ct);
            for (var i = 1; i <= ClientDunning.EscalationThreshold; i++)
                await TestData.InsertInvoiceAsync(db, client, $"I-00000{i}", InvoiceStatus.Sent, yesterday, now, Ct);

            await RunOverdueJobAsync(scope);
            (await scope.SendAsync<GetClientDunning.Query, GetClientDunning.Response>(new GetClientDunning.Query(client), Ct)).Value.Escalated.Should().BeTrue();
        } // the job's transaction rolls back here, as a run that failed after the object's call would

        await using var after = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        (await after.SendAsync<GetClientDunning.Query, GetClientDunning.Response>(new GetClientDunning.Query(client), Ct)).Value
            .Should().Be(new GetClientDunning.Response(0, Escalated: false, NeedsAttention: false));
        (await after.Jobs.EnqueuedAsync<EscalateClient.Command>(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task APayment_TakesTheInvoiceOutOfTheCount() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        var now = DateTimeOffset.UtcNow;
        var yesterday = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
        var client = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, Ct);
        var first = await TestData.InsertInvoiceAsync(db, client, "I-000001", InvoiceStatus.Sent, yesterday, now, Ct);
        await TestData.InsertInvoiceAsync(db, client, "I-000002", InvoiceStatus.Sent, yesterday, now, Ct);
        await RunOverdueJobAsync(scope);
        (await scope.SendAsync<GetClientDunning.Query, GetClientDunning.Response>(new GetClientDunning.Query(client), Ct)).Value.NeedsAttention.Should().BeTrue();

        var paid = await scope.SendAsync<RecordPayment.Command, RecordPayment.Response>(new RecordPayment.Command(first), Ct);

        paid.Value.Status.Should().Be(nameof(InvoiceStatus.Paid));
        (await scope.SendAsync<GetClientDunning.Query, GetClientDunning.Response>(new GetClientDunning.Query(client), Ct)).Value
            .Should().Be(new GetClientDunning.Response(1, Escalated: false, NeedsAttention: false));
    }

    // The overdue job, run as its worker runs it (the application's code, which resolves the handler), in the test's scope and transaction.
    private static Task<Result<Unit>> RunOverdueJobAsync(ElarionTestScope scope) {
        return TestData.RunJobAsync<OverdueReminderJob.Command, Unit>(
            scope.GetRequiredService<IHandlerSender>(), new OverdueReminderJob.Command(), Ct);
    }
}
