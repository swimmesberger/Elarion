namespace Billing.Application.Modules.Invoicing.Services;

/// <summary>
/// The Invoicing module's port to the OCR engine that reads a receipt: the host supplies the engine from infrastructure.
/// Reading is the slow, CPU-bound part of a receipt, the reason scans are jobs in queues of their own with a limit per
/// node (<see cref="Receipts.ScanReceipt"/>).
/// </summary>
public interface IReceiptReader {
    /// <summary>Reads what a receipt says.</summary>
    /// <param name="fileName">The name the receipt was uploaded with.</param>
    /// <param name="content">The receipt's bytes.</param>
    /// <param name="ct">Cancels the reading.</param>
    /// <returns>What the engine found.</returns>
    Task<ReceiptText> ReadAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken ct);
}

/// <summary>What the OCR engine read off a receipt.</summary>
public sealed record ReceiptText {
    public required string Merchant { get; init; }
    public required long TotalCents { get; init; }
}
