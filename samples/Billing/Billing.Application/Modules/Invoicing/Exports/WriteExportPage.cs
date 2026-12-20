using System.Globalization;
using System.Text;
using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Exports;

/// <summary>
/// Writes the next page of an export and saves the export job's cursor, in one transaction: the page and the cursor that
/// says it was written commit together, or neither does. Only <see cref="ExportInvoices"/> sends it, in process, so it is
/// <c>[ApplicationOnly]</c>: it has no permission, and a caller that reaches it by type from outside the application
/// (gRPC, a custom transport, an endpoint of the host) is refused.
/// </summary>
[ApplicationOnly]
public sealed partial class WriteExportPage(ISqlSession db, IJobContext job)
    : IHandler<WriteExportPage.Command, Result<WriteExportPage.Response>> {
    /// <summary>The invoices on a page.</summary>
    public const int PageSize = 100;

    public sealed record Command(Guid ExportId, Guid ClientId, int Year, ExportCursor After) : ICommand;

    /// <param name="Lines">The invoices on the page written; 0 when there was none left and nothing was written.</param>
    /// <param name="Cursor">The cursor after the page.</param>
    public sealed record Response(int Lines, ExportCursor Cursor);

    public async ValueTask<Result<Response>> HandleAsync(Command command, CancellationToken ct) {
        var (from, to) = YearOf(command.Year);
        var invoices = await PageAsync(db, command.ClientId, from, to, command.After.LastInvoiceId, PageSize, ct);
        if (invoices.Count == 0) return new Response(0, command.After);

        var page = command.After.Page + 1;
        var csv = new StringBuilder();
        if (page == 1) csv.Append("number,due_date,amount_cents,currency,status\n");
        foreach (var invoice in invoices)
            csv.Append(CultureInfo.InvariantCulture,
                $"{invoice.Number},{invoice.DueDate:yyyy-MM-dd},{invoice.AmountCents},{invoice.Currency},{invoice.Status}\n");

        await db.InsertAsync(new InvoiceExportPage {
            ExportId = command.ExportId, Page = page, Lines = invoices.Count, Csv = csv.ToString()
        }, ct);
        var cursor = new ExportCursor(page, invoices[^1].Id);
        await job.SaveAsync(cursor, ct); // commits with the page, or not at all
        return new Response(invoices.Count, cursor);
    }

    /// <summary>The year's instants: from its first moment, UTC, to the first moment of the next.</summary>
    internal static (DateTimeOffset From, DateTimeOffset To) YearOf(int year) {
        var from = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return (from, from.AddYears(1));
    }

    // Invoice ids are version 7, so their order is the order they were created in, and the last id of a page is where the
    // next one starts.
    [SqlQuery("""
        SELECT id, owner_id, client_id, number, amount_cents, currency, status, due_date, created_at, sent_at, overdue_notice_sent_at
        FROM invoices
        WHERE client_id = @clientId AND created_at >= @from AND created_at < @to AND id > @after
        ORDER BY id
        LIMIT @limit
        """)]
    private static partial Task<List<Invoice>> PageAsync(ISqlStatementSession db, Guid clientId, DateTimeOffset from,
        DateTimeOffset to, Guid after, int limit, CancellationToken ct);
}
