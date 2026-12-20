using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Billing.Application.Modules.Invoicing.Handlers;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Sql;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The invoice email is a durable job (spec 0068): <see cref="CreateInvoice"/> stores it with the invoice, so a host
/// that stops before any worker ran it loses no mail. Against real PostgreSQL; the tests skip without a container
/// runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InvoiceEmailJobTests(BillingHost host) : IClassFixture<BillingHost> {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0068_SC001_AnInvoiceMail_IsSentByANewHost_AfterTheHostThatStoredTheInvoiceStopped() {
        host.SkipWhenUnavailable();
        Guid invoiceId;
        await using (var stored = host.CreateHost(runWorker: false)) {
            invoiceId = await CreateInvoiceAsync(stored.Services);
        } // the host stops here, with the job stored and run by no worker

        var sender = new RecordingEmailSender();
        await using var restarted = host.CreateHost(runWorker: true,
            services => services.AddScoped<IInvoiceEmailSender>(_ => sender));
        _ = restarted.Services; // starts the host, and its worker runs the due job
        var mail = await sender.Sent.Task.WaitAsync(WaitTimeout, Ct);
        var invoice = await FindInvoiceWhenSentAsync(restarted, invoiceId);

        mail.To.Should().Be("acme@example.com");
        invoice.Status.Should().Be(InvoiceStatus.Sent);
        sender.Count.Should().Be(1);
    }

    private static async Task<Guid> CreateInvoiceAsync(IServiceProvider services) {
        var context = new DispatchScopeContext();
        context.Set(BillingHost.Admin);
        await using var scope = services.CreateDispatchScope(context);
        var handlers = scope.ServiceProvider.GetRequiredService<IHandlerSender>();
        var client = await handlers.SendAsync<CreateClient.Command, CreateClient.Response>(
            new CreateClient.Command { Name = "Acme Corporation", Email = "acme@example.com" }, Ct);
        var invoice = await handlers.SendAsync<CreateInvoice.Command, CreateInvoice.Response>(
            new CreateInvoice.Command {
                ClientId = client.Value.Id, AmountCents = 1999, Currency = "EUR",
                DueDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30)
            }, Ct);
        invoice.IsSuccess.Should().BeTrue();
        return invoice.Value.InvoiceId;
    }

    // The job marks the invoice Sent after the mail went out, in a statement of its own.
    private static async Task<Invoice> FindInvoiceWhenSentAsync(WebApplicationFactory<Program> factory, Guid invoiceId) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(WaitTimeout);
        while (true) {
            await using var scope = factory.Services.CreateAsyncScope();
            var invoice = await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                .FindAsync(Invoice.ByKey(invoiceId), timeout.Token);
            if (invoice is { Status: InvoiceStatus.Sent }) return invoice;

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private sealed class RecordingEmailSender : IInvoiceEmailSender {
        private int _count;

        public TaskCompletionSource<InvoiceEmail> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public Task SendAsync(InvoiceEmail email, CancellationToken ct) {
            Interlocked.Increment(ref _count);
            Sent.TrySetResult(email);
            return Task.CompletedTask;
        }

        public Task SendReminderAsync(PaymentReminderEmail email, CancellationToken ct) {
            return Task.CompletedTask;
        }
    }
}
