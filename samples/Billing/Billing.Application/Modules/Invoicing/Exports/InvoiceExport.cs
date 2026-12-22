using Elarion.Abstractions;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Exports;

/// <summary>A row of <c>invoice_exports</c>: an export of a client's invoices of one year, complete once its job ended.</summary>
[SqlRecord("invoice_exports")]
public sealed partial record InvoiceExport {
    [SqlKey] public required Guid Id { get; init; }
    public required string OwnerId { get; init; }
    public required Guid ClientId { get; init; }
    public required int Year { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>
/// A row of <c>invoice_export_pages</c>: the CSV lines of one page of an export. The page is the key, so a page that
/// would be written twice fails the transaction that writes it.
/// </summary>
[SqlRecord("invoice_export_pages")]
public sealed partial record InvoiceExportPage {
    [SqlKey] public required Guid ExportId { get; init; }
    [SqlKey] public required int Page { get; init; }
    public required int Lines { get; init; }
    public required string Csv { get; init; }
}

/// <summary>
/// Where an export stands: the last page written and the last invoice on it. <see cref="ExportInvoices"/> saves it with
/// every page, so a retried or taken-over export goes on after it.
/// </summary>
/// <param name="Page">The last page written; 0 before the first.</param>
/// <param name="LastInvoiceId">The last invoice on that page; the export reads the invoices after it, in id order.</param>
public sealed record ExportCursor(int Page, Guid LastInvoiceId) {
    /// <summary>Nothing written yet.</summary>
    public static ExportCursor Start { get; } = new(0, Guid.Empty);
}

/// <summary>The current account has no export with the id.</summary>
[DeclaredError("invoices.export_not_found", ErrorKind.NotFound, Message = "The export does not exist.")]
public sealed partial record InvoiceExportNotFound(Guid ExportId);
