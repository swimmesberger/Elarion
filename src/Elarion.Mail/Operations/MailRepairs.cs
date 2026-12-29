using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Pipeline;
using Elarion.AmbientTenant;

namespace Elarion.Mail.Operations;

/// <summary>
/// What a person does about a mail that did not arrive (FR-050 to FR-053). The package itself never sends a mail a second time under
/// another key; here a person decides it, after everything that can be known was asked.
/// </summary>
[UsesCapability(ElarionCapability.Mail)]
internal sealed class MailRepairs(
    MailRecords records,
    Mailer mailer,
    IMailAccounts accounts,
    MailTransports transports,
    IUnitOfWork units,
    IServiceProvider services) {
    public static AppError NoSuchMail(Guid id) {
        return AppError.NotFound($"No mail has the id {id}.", MailOperationErrors.NotFound);
    }

    /// <summary>Sends the content of a mail under a new key, once.</summary>
    /// <remarks>It runs without a transaction, since it asks the mail service first.</remarks>
    public async ValueTask<Result<EnqueuedMail>> SendAgainAsync(Guid id, CancellationToken ct) {
        if (await records.FindAsync(id, ct).ConfigureAwait(false) is null || await records.ReadAsync(id, ct).ConfigureAwait(false) is not { } mail)
            return NoSuchMail(id);

        if (await FindSuccessorAsync(mail, ct).ConfigureAwait(false) is { } successor) return successor;
        if (mail.State == MailState.Uncertain)
            return AppError.BusinessRule("The mail may have been sent. Look it up at the mail service and settle it first.", MailErrorCodes.Uncertain);
        if (!MailRecords.CanBeSentAgain(mail.State))
            return AppError.BusinessRule($"The mail is {mail.State}. Only one that failed, expired or bounced is sent again.", MailOperationErrors.NotUndelivered);

        var files = mail.Confidential ? [] : await records.ReadFilesAsync(id, ct).ConfigureAwait(false);
        if (mail.Confidential || files.Any(static file => file.Content is null))
            // Who sent it again since the look above deleted the files here, in the transaction that wrote the new mail.
            return await FindSuccessorAsync(mail, ct).ConfigureAwait(false) is { } meanwhile
                ? meanwhile
                : AppError.BusinessRule("The content of the mail was deleted. Let the application write a new one.", MailErrorCodes.ContentGone);

        // An operator in no tenant sends a mail of a tenant from that tenant's account.
        using var tenant = TenantLabel.Enter(services, mail.TenantId);
        if (await accounts.GetAsync(ct).ConfigureAwait(false) is not { } account)
            return AppError.BusinessRule("There is no mail account.", MailErrorCodes.NoAccount);
        if (MailRules.Problem(account) is { } problem) return AppError.BusinessRule(problem, MailErrorCodes.InvalidAccount);
        if (await AskAsync(mail, account, ct).ConfigureAwait(false) is { } refused) return refused;

        var now = records.Now;
        var again = new MailRow {
            Id = Guid.CreateVersion7(), TenantId = mail.TenantId, State = MailState.Waiting, Recipient = mail.Recipient,
            // The sender of today: a wrong one is a reason for a mail to fail.
            Sender = account.From, ReplyTo = mail.ReplyTo, Subject = mail.Subject, Text = mail.Text, Html = mail.Html, Confidential = false,
            Unsubscribe = mail.Unsubscribe, OnceKey = mail.OnceKey, AgainOf = mail.Id, TraceId = Activity.Current?.TraceId.ToHexString(),
            CreatedAt = now, ExpiresAt = now + MailRules.LongestExpiry
        };
        await using var work = await units.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var stored = await mailer.StoreAsync(again, files, account, now, ct).ConfigureAwait(false);
        if (!stored.IsSuccess) return stored.Error;
        if (stored.Value.Outcome == EnqueuedMailOutcome.Added) await records.DropFilesAsync(mail.Id, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return stored;
    }

    /// <summary>A person says whether an uncertain mail was sent.</summary>
    public async ValueTask<Result<MailState>> SettleAsync(Guid id, bool wasSent, CancellationToken ct) {
        if (await records.SettleAsync(id, wasSent, ct).ConfigureAwait(false) is { } settled) return settled;

        return await records.FindAsync(id, ct).ConfigureAwait(false) is { } mail
            ? AppError.BusinessRule($"The mail is {mail.State}. Only an uncertain one can be settled.", MailOperationErrors.NotUncertain)
            : NoSuchMail(id);
    }

    // Sent again before, or enqueued again by the application with the same once-key.
    private async ValueTask<EnqueuedMail?> FindSuccessorAsync(MailRow mail, CancellationToken ct) {
        var successor = await records.FindAgainAsync(mail.Id, ct).ConfigureAwait(false);
        if (successor is null && mail.OnceKey is not null && MailRecords.CanBeSentAgain(mail.State))
            successor = await records.FindHolderAsync(mail.TenantId, mail.OnceKey, ct).ConfigureAwait(false);
        return successor is null ? null : new EnqueuedMail(successor.Id, successor.State, EnqueuedMailOutcome.AlreadyEnqueued);
    }

    // The people of a mail service can send a mail there as well, and a late success is not always told.
    private async ValueTask<AppError?> AskAsync(MailRow mail, MailAccount account, CancellationToken ct) {
        if (mail.ServiceMailId is not { } serviceMailId) return null;
        if (!mail.IsAt(account))
            return AppError.BusinessRule($"The mail account at {mail.Service} ({mail.ServiceAccount}) had the mail, and the host uses another one now, "
                                         + "so nobody can ask whether it was sent.", MailOperationErrors.ReceiptUnknown);

        var asked = await transports.For(account, services).GetReceiptAsync(account, serviceMailId, ct).ConfigureAwait(false);
        if (asked.Receipt is not { State: { } state } receipt)
            return AppError.BusinessRule($"The mail service does not say what became of the mail: {asked.Problem ?? "it answers a state this version does not know."}",
                MailOperationErrors.ReceiptUnknown);
        if (receipt.SentAgainAs is { } other)
            return AppError.BusinessRule($"The mail was sent again at the mail service, as {other}.", MailOperationErrors.SentMeanwhile);
        // A person who settled that it was not sent knows more than a service that still does not.
        if (MailRecords.CanBeSentAgain(state) || (state == MailState.Uncertain && mail.FailureCode == MailErrorCodes.SettledAsNotSent)) return null;

        return state == MailState.Uncertain
            ? AppError.BusinessRule("The mail service does not know whether it sent the mail. Settle it there first.", MailErrorCodes.Uncertain)
            : AppError.BusinessRule($"The mail service says that the mail is {state}.", MailOperationErrors.SentMeanwhile);
    }
}
