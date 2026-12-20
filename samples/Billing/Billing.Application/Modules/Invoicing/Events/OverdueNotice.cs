using Elarion.Abstractions;
using Billing.Application.Domain;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Events;

/// <summary>A handler-form consumer of <see cref="InvoiceOverdue"/>: it stamps the invoice's overdue notice time. It
/// runs after the overdue job committed, in a scope of its own; delivery is at least once, and stamping the time again
/// harms nothing.</summary>
[ConsumeEvent]
public sealed class OverdueNotice(ISqlSession db, TimeProvider clock) : IHandler<InvoiceOverdue> {
    public async ValueTask<Result> HandleAsync(InvoiceOverdue e, CancellationToken ct) {
        // One column by key, without loading the row; a missing invoice changes nothing.
        await db.UpdateAsync(
            Invoice.ByKey(e.InvoiceId), [Invoice.Set.OverdueNoticeSentAt(clock.GetUtcNow())], ct);
        return Result.Success();
    }
}
