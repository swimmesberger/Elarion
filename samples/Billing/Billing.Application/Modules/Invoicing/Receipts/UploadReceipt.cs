using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Receipts;

/// <summary>
/// Stores a client's receipt and enqueues its scan in the same transaction: the receipt exists exactly when its scan
/// does. The client's tier chooses the scan's queue here, at enqueue. Requires the <c>receipts.upload</c> permission
/// (ADR-0141).
/// </summary>
[Operation("receipts.upload")]
[Description("Stores a client's receipt and reads it in the background, premium clients first.")]
public sealed class UploadReceipt(ISqlSession db, ICurrentUser user, IJobs jobs, TimeProvider clock)
    : IHandler<UploadReceipt.Command, Result<UploadReceipt.Response, ReceiptClientNotFound>> {
    public sealed record Command : ICommand {
        public required Guid ClientId { get; init; }

        [StringLength(200, MinimumLength = 1)]
        public required string FileName { get; init; }

        [Description("The receipt's bytes, base64 in JSON: a photo or a one-page PDF of at most 1 MB.")]
        [Length(1, 1024 * 1024)]
        public required byte[] Content { get; init; }
    }

    /// <param name="ReceiptId">The stored receipt.</param>
    /// <param name="ScanJobId">The scan's job, which the Jobs page follows.</param>
    public sealed record Response(Guid ReceiptId, Guid ScanJobId);

    public async ValueTask<Result<Response, ReceiptClientNotFound>> HandleAsync(Command command, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(command.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new ReceiptClientNotFound(command.ClientId);

        var receipt = await db.InsertAsync(new Receipt {
            Id = Guid.CreateVersion7(),
            OwnerId = user.UserId,
            ClientId = client.Id,
            FileName = command.FileName,
            Content = command.Content,
            UploadedAt = clock.GetUtcNow()
        }, ct);

        // The queue is chosen now and kept: the scan of a client who turns premium tomorrow still waits where it was
        // enqueued today. Null is the job's own queue, ScanReceipt.StandardQueue.
        var scan = await jobs.EnqueueAsync(
            new ScanReceipt.Command(receipt.Id),
            new JobOptions { Queue = client.Tier == ClientTier.Premium ? ScanReceipt.PremiumQueue : null },
            ct);
        return new Response(receipt.Id, scan.Id);
    }
}
