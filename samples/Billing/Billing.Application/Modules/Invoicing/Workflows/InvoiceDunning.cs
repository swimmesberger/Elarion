using Billing.Application.Modules.Invoicing.Jobs;
using Elarion.Abstractions;
using Elarion.Abstractions.Workflows;

namespace Billing.Application.Modules.Invoicing.Workflows;

/// <summary>
/// The dunning of one overdue invoice, over weeks: a first reminder, up to <see cref="FirstWait"/> for the payment, a
/// second reminder, up to <see cref="SecondWait"/> more, then the handover to collections. A payment ends the run at
/// either wait. <see cref="Jobs.OverdueReminderJob"/> starts a run per invoice, keyed by <see cref="KeyOf"/>, in the
/// transaction that flags the invoice; <see cref="Handlers.RecordPayment"/> sends <see cref="Paid"/> to it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a workflow.</b> The process waits for a person (the client paying) and for deadlines, for days. As jobs it
/// would be a status column, a deadline job to move or cancel on every payment, and a handler that checks both; here it
/// is one method, and an operator sees each run with its steps and what it waits for (<c>workflows.runs.get</c>). A run
/// that waits holds nothing: it is a row, and a message that is due when its wait times out or the signal arrives.
/// </para>
/// <para>
/// <b>Why not the durable object.</b> <see cref="Objects.ClientDunning"/> holds the rule across a client's invoices at
/// one moment (escalate once, when several are overdue). This is the process of one invoice through time. Neither reads the
/// other's state.
/// </para>
/// <para>
/// <b>Replay.</b> The method runs again from its start at every advance, and every step it has done answers from its
/// record, so it decides only on its input and the answers: no clock, no service. The reminders and the handover are
/// <c>[Job]</c> handlers, so each step runs as its job, with that job's retries.
/// </para>
/// </remarks>
[Workflow("invoicing.dunning")]
public sealed class InvoiceDunning : IWorkflow<InvoiceDunning.Input> {
    /// <summary>How long the run waits for the payment after the first reminder.</summary>
    public static readonly TimeSpan FirstWait = TimeSpan.FromDays(14);

    /// <summary>How long the run waits for the payment after the second reminder.</summary>
    public static readonly TimeSpan SecondWait = TimeSpan.FromDays(7);

    /// <summary>The client paid the invoice.</summary>
    public static readonly Signal<Payment> Paid = new("paid");

    /// <summary>The run of an invoice: one at a time, since a start while one is open answers that one.</summary>
    public static string KeyOf(Guid invoiceId) => $"invoice:{invoiceId:N}";

    public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
        var first = await run.StepAsync("reminder-1", new SendPaymentReminder.Command(input.InvoiceId, 1));
        if (!first.IsSuccess) return first.Error;
        if (await run.WaitAsync(Paid, FirstWait) is not null) return Result.Success();

        var second = await run.StepAsync("reminder-2", new SendPaymentReminder.Command(input.InvoiceId, 2));
        if (!second.IsSuccess) return second.Error;
        if (await run.WaitAsync(Paid, SecondWait) is not null) return Result.Success();

        var handOver = await run.StepAsync("hand-over", new HandOverInvoice.Command(input.InvoiceId));
        return handOver.IsSuccess ? Result.Success() : handOver.Error;
    }

    /// <summary>The run's input: the invoice, by id; the steps read the rest.</summary>
    public sealed record Input(Guid InvoiceId);

    /// <summary>The value of <see cref="Paid"/>.</summary>
    public sealed record Payment(DateTimeOffset PaidAt);
}
