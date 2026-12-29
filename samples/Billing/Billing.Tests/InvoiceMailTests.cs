using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Billing.Application.Modules.Invoicing.Handlers;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Mail;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The invoice's mail is stored with the invoice (spec 0158): a host that stops before any worker sent it loses none, and
/// <see cref="GetSendStatus"/> says what became of it. Against real PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InvoiceMailTests(BillingHost host) : IClassFixture<BillingHost> {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0158_SC003_AnInvoicesMail_IsSentByANewHost_AfterTheHostThatStoredTheInvoiceStopped() {
        host.SkipWhenUnavailable();
        Guid invoiceId;
        await using (var stored = host.CreateHost(runWorker: false)) {
            invoiceId = await CreateInvoiceAsync(stored.Services);
            (await SendStatusAsync(stored.Services, invoiceId)).Should().Be(MailState.Waiting);
        } // the host stops here, with the mail stored and sent by nobody

        await using var restarted = host.CreateHost(runWorker: true);
        _ = restarted.Services; // starts the host, and its worker sends the mail
        await WaitForAsync(async () => await SendStatusAsync(restarted.Services, invoiceId) == MailState.Captured);

        var invoice = await FindAsync(invoiceId);
        var mail = (await host.Mail.ListAsync(Ct)).Should().ContainSingle().Subject;
        mail.Id.Should().Be(invoice.MailId!.Value);
        mail.Content.To.Should().Be("acme@example.com");
        mail.Content.Subject.Should().Be($"Invoice {invoice.Number}");
        mail.Content.Text.Should().Contain("19.99 EUR");
        invoice.Status.Should().Be(InvoiceStatus.Sent);
    }

    private static Task<Guid> CreateInvoiceAsync(IServiceProvider services) {
        return AsAdminAsync(services, static async handlers => {
            var client = await handlers.SendAsync<CreateClient.Command, CreateClient.Response>(
                new CreateClient.Command { Name = "Acme Corporation", Email = "acme@example.com" }, Ct);
            var invoice = await handlers.SendAsync<CreateInvoice.Command, CreateInvoice.Response>(
                new CreateInvoice.Command {
                    ClientId = client.Value.Id, AmountCents = 1999, Currency = "EUR",
                    DueDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30)
                }, Ct);
            invoice.IsSuccess.Should().BeTrue();
            return invoice.Value.InvoiceId;
        });
    }

    private static Task<MailState?> SendStatusAsync(IServiceProvider services, Guid invoiceId) {
        return AsAdminAsync(services, async handlers => (await handlers.SendAsync<GetSendStatus.Query, GetSendStatus.Response>(
            new GetSendStatus.Query(invoiceId), Ct)).Value.Mail);
    }

    private static async Task<T> AsAdminAsync<T>(IServiceProvider services, Func<IHandlerSender, Task<T>> call) {
        var context = new DispatchScopeContext();
        context.Set(BillingHost.Admin);
        await using var scope = services.CreateDispatchScope(context);
        return await call(scope.ServiceProvider.GetRequiredService<IHandlerSender>());
    }

    private async Task<Invoice> FindAsync(Guid invoiceId) {
        return await host.RunInScopeAsync((services, ct) => services.GetRequiredService<ISqlSession>()
            .FindAsync(Invoice.ByKey(invoiceId), ct).AsTask(), cancellationToken: Ct) ?? throw new InvalidOperationException("No invoice.");
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(WaitTimeout);
        while (!await condition()) await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }
}
