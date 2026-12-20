using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Exports;

/// <summary>
/// An export, and its CSV once it is complete. While the export runs, the Jobs page shows how far it is. Requires the
/// <c>invoices.getExport</c> permission (ADR-0141).
/// </summary>
[Operation("invoices.getExport")]
public sealed partial class GetInvoiceExport(ISqlSession db, ICurrentUser user)
    : IHandler<GetInvoiceExport.Query, Result<GetInvoiceExport.Response, InvoiceExportNotFound>> {
    public sealed record Query(Guid ExportId) : IQuery;

    /// <param name="Csv">The invoices as CSV; null until the export is complete.</param>
    public sealed record Response(Guid ExportId, int Year, DateTimeOffset? CompletedAt, string? Csv);

    public async ValueTask<Result<Response, InvoiceExportNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var export = await db.FindAsync(InvoiceExport.ByKey(query.ExportId), ct);
        if (export is null || export.OwnerId != user.UserId) return new InvoiceExportNotFound(query.ExportId);
        if (export.CompletedAt is null) return new Response(export.Id, export.Year, null, null);

        var pages = await PagesAsync(db, export.Id, ct);
        return new Response(export.Id, export.Year, export.CompletedAt, string.Concat(pages.Select(static p => p.Csv)));
    }

    [SqlQuery("SELECT export_id, page, lines, csv FROM invoice_export_pages WHERE export_id = @exportId ORDER BY page")]
    private static partial Task<List<InvoiceExportPage>> PagesAsync(ISqlStatementSession db, Guid exportId, CancellationToken ct);
}
