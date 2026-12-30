using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary><see cref="IMailer"/> on the scope's session: a record and a message with one id, in the caller's transaction.</summary>
internal sealed class Mailer(ISqlSession session, IQueueStore queue, MailRecords records, IMailAccounts accounts, IServiceProvider services) : IMailer {
    // The mail that holds a once-key may end between two looks at it.
    private const int Attempts = 5;

    /// <inheritdoc />
    public async ValueTask<Result<EnqueuedMail>> EnqueueAsync(OutgoingMail mail, MailSendOptions? options = null, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(mail);
        RequireStore();
        if (MailRules.Check(mail) is { } refused) return refused;
        if (MailRules.CheckOnceKey(options?.OnceKey) is { } badKey) return badKey;

        var now = records.Now;
        var times = MailRules.Times(options, now);
        if (!times.IsSuccess) return times.Error;
        if (mail.Confidential && services.GetService<IColumnProtector>() is null)
            return AppError.BusinessRule("The host protects no columns, so it keeps no confidential mail. Add Elarion.DataProtection.", MailErrorCodes.NoProtection);
        if (await accounts.GetAsync(ct).ConfigureAwait(false) is not { } account)
            return AppError.BusinessRule("There is no mail account.", MailErrorCodes.NoAccount);
        if (MailRules.Problem(account) is { } problem) return AppError.BusinessRule(problem, MailErrorCodes.InvalidAccount);

        return await StoreAsync(RowOf(mail, options, account, times.Value.ExpiresAt, now), FilesOf(mail), account, times.Value.DueAt, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MailInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        RequireStore();
        return ids.Count == 0 ? [] : [.. (await records.FindAsync(ids, ct).ConfigureAwait(false)).Select(static row => row.ToInfo())];
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelAsync(Guid id, CancellationToken ct = default) {
        RequireStore();
        if (await records.FindAsync(id, ct).ConfigureAwait(false) is not { State: MailState.Waiting, InDoubtSince: null }) return false;

        await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await queue.CancelWaitingAsync(id, ct).ConfigureAwait(false) != MessageChange.Made) return false;

        // The queue ended the message, and with it the mail. A call that began meanwhile left it in doubt, and it became Uncertain, which no
        // cancel may do: all of it is undone.
        var state = (await records.FindAsync(id, ct).ConfigureAwait(false))?.State;
        if (state is not (MailState.Cancelled or MailState.Expired)) return false;

        await work.CommitAsync(ct).ConfigureAwait(false);
        return state == MailState.Cancelled;
    }

    /// <summary>Writes the record, its files and its message, or answers the mail that has its once-key.</summary>
    internal async ValueTask<Result<EnqueuedMail>> StoreAsync(MailRow row, IReadOnlyList<MailFileRow> files, MailAccount account, DateTimeOffset dueAt,
        CancellationToken ct) {
        await using var own = session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
        for (var attempt = 0; attempt < Attempts; attempt++) {
            if (await records.InsertAsync(row, [.. files.Select(file => file with { MailId = row.Id })], ct).ConfigureAwait(false)) {
                await queue.EnqueueAsync(MailSendLayer.MessageOf(row, account, dueAt), ct).ConfigureAwait(false);
                if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
                return new EnqueuedMail(row.Id, MailState.Waiting, EnqueuedMailOutcome.Added);
            }

            if (row.OnceKey is not null && await records.FindHolderAsync(row.OnceKey, ct).ConfigureAwait(false) is { } holder)
                return new EnqueuedMail(holder.Id, holder.State, EnqueuedMailOutcome.AlreadyEnqueued);
            if (row.AgainOf is { } first && await records.FindAgainAsync(first, ct).ConfigureAwait(false) is { } again)
                return new EnqueuedMail(again.Id, again.State, EnqueuedMailOutcome.AlreadyEnqueued);
        }

        return AppError.Conflict("Another mail with the same once-key changed at the same time.", "concurrency.mail_once_key");
    }

    private MailRow RowOf(OutgoingMail mail, MailSendOptions? options, MailAccount account, DateTimeOffset expiresAt, DateTimeOffset now) {
        var id = Guid.CreateVersion7();
        var content = mail.Confidential
            ? services.GetRequiredService<IColumnProtector>().Protect(MailRecords.PurposeOf(id),
                JsonSerializer.Serialize(new MailContent(mail.Subject, mail.Text, mail.Html), MailStoredJson.Default.MailContent))
            : null;
        return new MailRow {
            Id = id, State = MailState.Waiting, Recipient = mail.To, Sender = account.From,
            ReplyTo = mail.ReplyTo ?? account.ReplyTo, Subject = mail.Confidential ? null : mail.Subject, Text = mail.Confidential ? null : mail.Text,
            Html = mail.Confidential ? null : mail.Html, ProtectedContent = content, Confidential = mail.Confidential,
            Unsubscribe = mail.Unsubscribe?.AbsoluteUri, OnceKey = options?.OnceKey, TraceId = Activity.Current?.TraceId.ToHexString(),
            CreatedAt = now, ExpiresAt = expiresAt
        };
    }

    private static List<MailFileRow> FilesOf(OutgoingMail mail) {
        var rows = new List<MailFileRow>();
        foreach (var file in mail.Attachments) rows.Add(RowOf(file, file.FileName!, null, rows.Count));
        foreach (var (contentId, file) in mail.InlineImages)
            rows.Add(RowOf(file, file.FileName ?? $"image-{rows.Count - mail.Attachments.Count + 1}.{MailRules.ImageExtension(file)}", contentId, rows.Count));
        return rows;
    }

    private static MailFileRow RowOf(ElarionFile file, string name, string? contentId, int position) {
        return new MailFileRow {
            MailId = Guid.Empty, Position = position, FileName = name, ContentType = file.ContentType, ContentId = contentId,
            Size = file.Bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Bytes.Span)), Content = file.Bytes.ToArray()
        };
    }

    // Where the host keeps several stores, the application's own has no mails.
    private void RequireStore() {
        if (StoreScope.In(services).Key is null && services.GetService<IStoreLoop>() is not null)
            throw new InvalidOperationException(
                "A mail is in one of the host's stores, and this scope is in none of them, or in the application's own. Open the scope in that store "
                + "first (IStoreLoop.Store; with Elarion.Tenancy also ITenantContext.Scope or ITenantLoop).");
    }
}
