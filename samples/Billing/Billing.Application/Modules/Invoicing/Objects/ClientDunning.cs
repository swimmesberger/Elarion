using Billing.Application.Modules.Invoicing.Jobs;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Settings;

namespace Billing.Application.Modules.Invoicing.Objects;

/// <summary>
/// A durable object per client, keyed by the client's id: the rule across a client's invoices. It counts the client's
/// overdue invoices and escalates the client to collections once, when <see cref="DunningSettings.CollectionsAfter"/> of them
/// are overdue at the same time. The build writes <c>IClientDunning</c> and its handle; handlers reach it through
/// <c>IDurableObjects</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an object.</b> The rule is read-decide-write on one client's count, which many invoices change: two overdue
/// invoices counted at once must not both read "two" and both escalate, or neither. The calls of one client run one at a
/// time on every node, and each call is a transaction of the state inside the caller's transaction: the overdue job
/// flags the invoice, counts it here and enqueues the escalation in one commit, and a failed run leaves all three
/// undone. Nothing is in memory between calls and nothing has to be kept alive.
/// </para>
/// <para>
/// <b>Why not an actor.</b> An actor keeps its state in memory and writes a snapshot in a commit of its own, so the count
/// could be ahead of, or behind, the invoices' status after a crash. That is right for live values that may be lost, such
/// as the quotes the LiveQuotes sample keeps in its <c>StockQuoteActor</c>, and wrong for a decision the application owes
/// somebody.
/// </para>
/// <para>
/// <b>Why not the workflow.</b> <see cref="Workflows.InvoiceDunning"/> is the process of one invoice over weeks: remind,
/// wait, remind, wait, hand over. This object is the rule over all of a client's invoices at one moment. Neither needs
/// the other's state, so they are kept apart.
/// </para>
/// </remarks>
[DurableObject("invoicing.clientDunning")]
public sealed class ClientDunning(IDurableObjectContext<Guid, ClientDunningState> self, IJobs jobs, ISettingsManager settings) {
    /// <summary>
    /// Counts <paramref name="invoiceId"/> as overdue; a second call for the same invoice changes nothing. At the
    /// threshold it escalates the client, once, by enqueueing <see cref="EscalateClient"/>: the job commits with the count
    /// or not at all, and talks to the agency after the commit.
    /// </summary>
    public async ValueTask<Result> InvoiceOverdueAsync(Guid invoiceId, CancellationToken ct) {
        var state = self.State ?? ClientDunningState.Initial;
        if (state.OverdueInvoices.Contains(invoiceId)) return Result.Success();

        var next = state with { OverdueInvoices = [.. state.OverdueInvoices, invoiceId] };
        if (!next.Escalated && next.OverdueInvoices.Count >= await settings.GetAsync(DunningSettings.CollectionsAfter, cancellationToken: ct)) {
            next = next with { Escalated = true };
            await jobs.EnqueueAsync(new EscalateClient.Command(self.Key, next.OverdueInvoices.Count), ct);
        }

        self.State = next;
        return Result.Success();
    }

    /// <summary>
    /// The invoice is no longer overdue: paid. When none of the client's invoices is overdue any more, the object is
    /// cleared and leaves nothing in the database; a client who falls behind again later is escalated again.
    /// </summary>
    public ValueTask<Result> InvoiceSettledAsync(Guid invoiceId, CancellationToken ct) {
        if (self.State is not { } state || !state.OverdueInvoices.Contains(invoiceId)) return new(Result.Success());

        var remaining = state.OverdueInvoices.Where(id => id != invoiceId).ToList();
        if (remaining.Count == 0) self.Clear();
        else self.State = state with { OverdueInvoices = remaining };
        return new(Result.Success());
    }

    /// <summary>Where the client stands; waits for no other call and opens no transaction.</summary>
    [ReadsOnly]
    public async ValueTask<Result<DunningStanding>> StandingAsync(CancellationToken ct) {
        var state = self.State ?? ClientDunningState.Initial;
        var count = state.OverdueInvoices.Count;
        var threshold = await settings.GetAsync(DunningSettings.CollectionsAfter, cancellationToken: ct);
        return new DunningStanding {
            OverdueCount = count,
            Escalated = state.Escalated,
            NeedsAttention = !state.Escalated && count == threshold - 1
        };
    }
}

/// <summary>What <see cref="ClientDunning"/> keeps of a client: the overdue invoices and whether it escalated.</summary>
public sealed record ClientDunningState {
    /// <summary>The state of a client none of whose invoices is overdue.</summary>
    public static ClientDunningState Initial { get; } = new() { OverdueInvoices = [], Escalated = false };

    /// <summary>The client's invoices that are overdue now; the ids make a repeated call count nothing twice.</summary>
    public required IReadOnlyList<Guid> OverdueInvoices { get; init; }

    /// <summary>Whether the client was handed to collections since its invoices fell overdue.</summary>
    public required bool Escalated { get; init; }
}

/// <summary>Where a client stands in dunning, as a page shows it.</summary>
public sealed record DunningStanding {
    public required int OverdueCount { get; init; }
    public required bool Escalated { get; init; }

    /// <summary>One more overdue invoice escalates the client.</summary>
    public required bool NeedsAttention { get; init; }
}
