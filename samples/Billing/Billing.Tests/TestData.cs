using Billing.Application.Domain;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;

namespace Billing.Tests;

/// <summary>Rows the tests arrange, owned by the caller <see cref="BillingHost.Admin"/> stands for.</summary>
internal static class TestData {
    public const string Owner = "test-admin";

    /// <summary>
    /// Sends a job's command as the job worker runs it: as an application call. A job's handler is no operation, so sent
    /// from anywhere else (a test, an endpoint) it is refused with <c>Forbidden</c>.
    /// </summary>
    public static async Task<Result<TResponse>> RunJobAsync<TCommand, TResponse>(IHandlerSender sender, TCommand command,
        CancellationToken ct) where TCommand : notnull {
        using var call = ApplicationCall.Begin();
        return await sender.SendAsync<TCommand, TResponse>(command, ct);
    }

    public static async Task<Guid> InsertClientAsync(ISqlSession db, string number, ClientTier tier, DateTimeOffset now,
        CancellationToken ct) {
        var id = Guid.CreateVersion7();
        await db.InsertAsync(new Client {
            Id = id, OwnerId = Owner, Number = number, Name = $"Client {number}", Email = $"{number.ToLowerInvariant()}@example.com",
            CreatedAt = now, Tier = tier
        }, ct);
        return id;
    }

    public static async Task<Guid> InsertInvoiceAsync(ISqlSession db, Guid client, string number, InvoiceStatus status,
        DateOnly dueDate, DateTimeOffset now, CancellationToken ct) {
        var id = Guid.CreateVersion7();
        await db.InsertAsync(new Invoice {
            Id = id, OwnerId = Owner, ClientId = client, Number = number, AmountCents = 1999, Currency = "EUR",
            Status = status, DueDate = dueDate, CreatedAt = now
        }, ct);
        return id;
    }

    public static async Task<InvoiceStatus?> StatusAsync(ISqlSession db, Guid invoice, CancellationToken ct) {
        return (await db.FindAsync(Invoice.ByKey(invoice), ct))?.Status;
    }
}
