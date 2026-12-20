using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Billing.Application.Domain;
using Billing.Application.Modules.Invoicing.Handlers;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;

namespace Billing.Application.Modules.Invoicing.Exports;

/// <summary>
/// Starts an export of a client's invoices of one year: stores the export and enqueues its job in one transaction. The
/// answer names the job, which the Jobs page shows with its progress while it runs. Requires the
/// <c>invoices.export</c> permission (ADR-0141).
/// </summary>
[Operation("invoices.export")]
[Description("Exports a client's invoices of one year as CSV, in the background.")]
public sealed class StartInvoiceExport(ISqlSession db, ICurrentUser user, IJobs jobs, TimeProvider clock)
    : IHandler<StartInvoiceExport.Command, Result<StartInvoiceExport.Response, InvoiceClientNotFound>> {
    public sealed record Command : ICommand {
        public required Guid ClientId { get; init; }

        [Range(2000, 2100)]
        public required int Year { get; init; }
    }

    /// <param name="ExportId">The export, which <see cref="GetInvoiceExport"/> reads.</param>
    /// <param name="JobId">The export's job.</param>
    public sealed record Response(Guid ExportId, Guid JobId);

    public async ValueTask<Result<Response, InvoiceClientNotFound>> HandleAsync(Command command, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(command.ClientId), ct);
        if (client is null || client.OwnerId != user.UserId) return new InvoiceClientNotFound(command.ClientId);

        var export = await db.InsertAsync(new InvoiceExport {
            Id = Guid.CreateVersion7(),
            OwnerId = user.UserId,
            ClientId = client.Id,
            Year = command.Year,
            RequestedAt = clock.GetUtcNow()
        }, ct);
        var job = await jobs.EnqueueAsync(new ExportInvoices.Command(export.Id, client.Id, command.Year), ct);
        return new Response(export.Id, job.Id);
    }
}
