using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Exports;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The yearly export is a long job (<see cref="ExportInvoices"/>): it writes a page at a time, saves its cursor with each
/// page, and an attempt after an interruption goes on where the last one stopped. Against real PostgreSQL; the tests
/// skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InvoiceExportTests(BillingHost host) : IClassFixture<BillingHost> {
    private const int Invoices = 2 * WriteExportPage.PageSize + 50; // three pages, the last one short

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnExportInterruptedAfterTwoPages_GoesOnFromItsCursor_AndWritesNoPageTwice() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        var year = DateTimeOffset.UtcNow.Year;
        var started = await host.RunInScopeAsync(async (services, ct) => {
            var db = services.GetRequiredService<ISqlSession>();
            var now = DateTimeOffset.UtcNow;
            var client = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, ct);
            for (var i = 1; i <= Invoices; i++)
                await TestData.InsertInvoiceAsync(db, client, $"I-{i:D6}", InvoiceStatus.Sent,
                    DateOnly.FromDateTime(now.UtcDateTime), now, ct);
            var export = await services.GetRequiredService<IHandlerSender>()
                .SendAsync<StartInvoiceExport.Command, StartInvoiceExport.Response>(
                    new StartInvoiceExport.Command { ClientId = client, Year = year }, ct);
            return export.Value;
        }, BillingHost.Admin, Ct);

        // Another transaction holds the key of page 3, so the first attempt stops there, after pages 1 and 2 committed.
        await using (var blocker = host.Services.CreateAsyncScope()) {
            await using var transaction = await blocker.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await blocker.ServiceProvider.GetRequiredService<ISqlSession>().InsertAsync(new InvoiceExportPage {
                ExportId = started.ExportId, Page = 3, Lines = 0, Csv = ""
            }, Ct);

            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var firstAttempt = host.Jobs.RunDueAsync(interrupt.Token);
            await WaitForPagesAsync(started.ExportId, 2);
            (await host.Jobs.SavedStateAsync<ExportCursor>(started.JobId, Ct))!.Page.Should().Be(2);
            await interrupt.CancelAsync(); // the node stops: the job waits again, its attempt not used up
            try {
                await firstAttempt;
            }
            catch (OperationCanceledException) {
                // The drain itself was cancelled; the job is stored as waiting either way.
            }
        } // the blocker rolls back: page 3 is free

        var runs = await host.Jobs.RunDueAsync(Ct);

        runs.Should().ContainSingle(r => r.Job.Id == started.JobId).Which.Succeeded.Should().BeTrue();
        var pages = await PagesAsync(started.ExportId);
        pages.Select(static p => p.Page).Should().Equal(1, 2, 3);
        pages.Sum(static p => p.Lines).Should().Be(Invoices);
        var export = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IHandlerSender>()
            .SendAsync<GetInvoiceExport.Query, GetInvoiceExport.Response>(new GetInvoiceExport.Query(started.ExportId), ct)
            .AsTask(), BillingHost.Admin, Ct);
        export.Value.Csv!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(Invoices + 1, "a header and a line per invoice");
    }

    private async Task WaitForPagesAsync(Guid exportId, int count) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(WaitTimeout);
        while ((await PagesAsync(exportId)).Count < count) await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
    }

    private Task<List<InvoiceExportPage>> PagesAsync(Guid exportId) {
        return host.RunInScopeAsync((services, ct) => services.GetRequiredService<ISqlSession>()
            .QueryAsync<InvoiceExportPage>($"SELECT export_id, page, lines, csv FROM invoice_export_pages WHERE export_id = {exportId} ORDER BY page", ct),
            cancellationToken: Ct);
    }
}
