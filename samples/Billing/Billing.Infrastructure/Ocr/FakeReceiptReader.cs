using Billing.Application.Modules.Invoicing.Services;

namespace Billing.Infrastructure.Ocr;

/// <summary>
/// A stand-in for the OCR engine behind the Invoicing module's port: it waits a moment and answers a canned result. The
/// real engine is the slow, CPU-bound part, seconds of a core per receipt, and the reason scans wait in queues of their
/// own with a limit per node (see <c>ScanReceipt</c> and <c>Elarion:Queues:ByName</c> in the host's appsettings.json).
/// </summary>
public sealed class FakeReceiptReader : IReceiptReader {
    public async Task<ReceiptText> ReadAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken ct) {
        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        return new ReceiptText { Merchant = "Corner Café", TotalCents = 1250 };
    }
}
