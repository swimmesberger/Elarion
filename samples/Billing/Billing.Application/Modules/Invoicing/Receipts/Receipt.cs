using Elarion.Abstractions;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Receipts;

/// <summary>
/// A row of <c>receipts</c>: a receipt a client handed in, and what <see cref="ScanReceipt"/> read off it, nothing until
/// the scan ran. The content is small and kept in the row.
/// </summary>
[SqlRecord("receipts")]
public sealed partial record Receipt {
    [SqlKey] public required Guid Id { get; init; }
    public required string OwnerId { get; init; }
    public required Guid ClientId { get; init; }
    public required string FileName { get; init; }
    public required byte[] Content { get; init; }
    public required DateTimeOffset UploadedAt { get; init; }
    public DateTimeOffset? ScannedAt { get; init; }
    public string? Merchant { get; init; }
    public long? TotalCents { get; init; }
}

/// <summary>No client of the current account has the id the receipt names.</summary>
[DeclaredError("receipts.client_not_found", ErrorKind.NotFound, Message = "The receipt names a client that does not exist.")]
public sealed partial record ReceiptClientNotFound(Guid ClientId);

/// <summary>The current account has no receipt with the id.</summary>
[DeclaredError("receipts.not_found", ErrorKind.NotFound, Message = "The receipt does not exist.")]
public sealed partial record ReceiptNotFound(Guid ReceiptId);
