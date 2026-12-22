using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Exports;

/// <summary>
/// Exports a client's invoices of one year as CSV, a page at a time, and follows itself on the Jobs page: it reports how
/// far it is, and saves its cursor with every page, so an attempt after a failure, a crash or an operator's retry goes on
/// after the last page written instead of starting again.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a long job.</b> A year of invoices takes minutes. Without a transaction of its own, the job holds no row and no
/// connection for that time; each page is a command of its own, <see cref="WriteExportPage"/>, whose transaction writes
/// the page's rows and the cursor together. A page is written once: it commits with the cursor that says it was, or
/// neither commits and the next attempt writes it.
/// </para>
/// <para>
/// <b>One at a time.</b> The key is the client and the year: a second export of the same year waits until the first ended,
/// on any node, and the exports of other clients run beside it.
/// </para>
/// </remarks>
[Job("invoicing.exportInvoices", Queue = "exports")]
[JobKey("invoice-export", nameof(Command.ClientYear))]
[NoTransaction]
public sealed partial class ExportInvoices(IJobContext job, IHandlerSender sender, ISqlSession db, TimeProvider clock)
    : IHandler<ExportInvoices.Command> {
    public sealed record Command(Guid ExportId, Guid ClientId, int Year) : ICommand {
        /// <summary>The job's key: one export of a client's year at a time.</summary>
        public string ClientYear => $"{ClientId:N}:{Year}";
    }

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var cursor = await job.LoadAsync<ExportCursor>(ct) ?? ExportCursor.Start; // where the last attempt stopped
        var (from, to) = WriteExportPage.YearOf(command.Year);
        var total = await CountAsync(db, command.ClientId, from, to, ct);
        var pages = Math.Max(1, (int)((total + WriteExportPage.PageSize - 1) / WriteExportPage.PageSize));

        while (true) {
            var written = await sender.SendAsync<WriteExportPage.Command, WriteExportPage.Response>(
                new WriteExportPage.Command(command.ExportId, command.ClientId, command.Year, cursor), ct);
            if (!written.IsSuccess) return written.Error;
            if (written.Value.Lines == 0) break; // no invoice after the cursor: done

            cursor = written.Value.Cursor;
            await job.ReportAsync(Math.Min(100, cursor.Page * 100 / pages), $"page {cursor.Page} of {pages}", ct);
        }

        await db.UpdateAsync(InvoiceExport.ByKey(command.ExportId), [InvoiceExport.Set.CompletedAt(clock.GetUtcNow())], ct);
        return Result.Success();
    }

    [SqlQuery("""
        SELECT count(*) FROM invoices
        WHERE client_id = @clientId AND created_at >= @from AND created_at < @to
        """)]
    private static partial Task<long> CountAsync(
        ISqlStatementSession db, Guid clientId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
