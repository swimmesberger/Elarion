using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Receipts;

/// <summary>
/// A receipt and what its scan read, nothing while the scan waits or runs. Requires the <c>receipts.get</c> permission
/// (ADR-0141).
/// </summary>
[Operation("receipts.get")]
public sealed class GetReceipt(ISqlSession db, ICurrentUser user)
    : IHandler<GetReceipt.Query, Result<GetReceipt.Response, ReceiptNotFound>> {
    public sealed record Query(Guid ReceiptId) : IQuery;

    public sealed record Response(
        Guid Id,
        Guid ClientId,
        string FileName,
        DateTimeOffset UploadedAt,
        DateTimeOffset? ScannedAt,
        string? Merchant,
        long? TotalCents);

    public async ValueTask<Result<Response, ReceiptNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var receipt = await db.FindAsync(Receipt.ByKey(query.ReceiptId), ct);
        if (receipt is null || receipt.OwnerId != user.UserId) return new ReceiptNotFound(query.ReceiptId);

        return new Response(receipt.Id, receipt.ClientId, receipt.FileName, receipt.UploadedAt, receipt.ScannedAt,
            receipt.Merchant, receipt.TotalCents);
    }
}
