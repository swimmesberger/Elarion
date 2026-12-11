using Elarion.Abstractions;
using Billing.Application.Domain;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Events;

/// <summary>A second handler-form consumer of <see cref="InvoiceOverdue"/> — it stamps the invoice's overdue
/// notice time. It coexists with the <see cref="Actors.ClientDunningActor"/>'s relay on the <em>same</em>
/// event: both are handler-form consumers, and each is registered keyed by its own identity, so both run
/// (ADR-0046). Before that fix, two handler-form consumers of one event silently collided.</summary>
[ConsumeEvent]
public sealed class OverdueNotice(ISqlSession db, TimeProvider clock) : IHandler<InvoiceOverdue> {
    public async ValueTask<Result> HandleAsync(InvoiceOverdue e, CancellationToken ct) {
        // One column by key, without loading the row; a missing invoice changes nothing.
        await db.UpdateAsync(
            Invoice.ByKey(e.InvoiceId), [Invoice.Set.OverdueNoticeSentAt(clock.GetUtcNow())], ct);
        return Result.Success();
    }
}
