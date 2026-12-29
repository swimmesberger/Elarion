using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;

namespace Billing.Application.Modules.Invoicing.Jobs;

/// <summary>
/// Tells the collections agency about a client with too many overdue invoices. <see cref="Objects.ClientDunning"/>
/// decides to escalate and enqueues this job in the same transaction; the call to the agency is here, because a call to
/// another system cannot be rolled back and may have to be retried while the agency is down.
/// </summary>
[Job("invoicing.escalateClient", Retry = CollectionsAgencyPolicy.Name)]
// The agency is outside the database: the job runs at least once, and its id, the same in every attempt, is the
// idempotency key the agency recognises a repeated call by.
[NoTransaction]
public sealed class EscalateClient(IJobContext job, ICollectionsAgency agency) : IHandler<EscalateClient.Command> {
    public sealed record Command(Guid ClientId, int OverdueInvoices) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await agency.EscalateClientAsync(command.ClientId, command.OverdueInvoices, job.Id.ToString("N"), ct);
        return Result.Success();
    }
}
