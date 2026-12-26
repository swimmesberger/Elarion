using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Receipts;

/// <summary>
/// Reads a receipt with the OCR engine and stores what it found. One job for both tiers of client: it waits in
/// <see cref="StandardQueue"/>, or in <see cref="PremiumQueue"/> when <see cref="UploadReceipt"/> names that queue at
/// enqueue for a premium client.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why queues of their own.</b> Reading is slow and CPU-bound. In the default queue a burst of scans would take every
/// place of a node and hold up the invoice mails behind them. The host's configuration
/// (<c>Elarion:Queues:ByName</c> in appsettings.json) gives the premium queue a priority, so a node offers a free place
/// to a premium scan first, and limits both queues per node, so scans never take every place. With the sample's
/// settings a node of eight places runs at most three premium and two free scans at once, and the mails, the reminders
/// and the exports keep the other places. A free scan starts only when no premium scan is due or the premium queue is at
/// its limit.
/// </para>
/// <para>
/// <b>Nodes that run no scans.</b> A node that only serves requests sets <c>PerNode</c> of both queues to <c>0</c>, for
/// example with the environment variables <c>Elarion__Jobs__Queues__ocr__PerNode=0</c> and
/// <c>Elarion__Jobs__Queues__ocr-premium__PerNode=0</c>. It still enqueues scans, and the nodes that have the CPU for
/// them run them.
/// </para>
/// </remarks>
[Job("invoicing.scanReceipt", Queue = StandardQueue, OtherQueues = [PremiumQueue])]
// Reading takes seconds and holds no transaction meanwhile. The job runs at least once; a receipt that has been read is
// not read again.
[NoTransaction]
public sealed class ScanReceipt(ISqlSession db, IReceiptReader reader, TimeProvider clock) : IHandler<ScanReceipt.Command> {
    /// <summary>The queue of the receipts of free clients, and the job's own.</summary>
    public const string StandardQueue = "ocr";

    /// <summary>The queue of the receipts of premium clients, served first.</summary>
    public const string PremiumQueue = "ocr-premium";

    public sealed record Command(Guid ReceiptId) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var receipt = await db.FindAsync(Receipt.ByKey(command.ReceiptId), ct);
        if (receipt is not { ScannedAt: null }) return Result.Success(); // read already, or deleted

        var text = await reader.ReadAsync(receipt.FileName, receipt.Content, ct);
        await db.UpdateAsync(Receipt.ByKey(receipt.Id), [
            Receipt.Set.Merchant(text.Merchant),
            Receipt.Set.TotalCents(text.TotalCents),
            Receipt.Set.ScannedAt(clock.GetUtcNow())
        ], ct);
        return Result.Success();
    }
}
