using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary>
/// The consumer of <c>mail.send</c> (ADR-0311): one message for each mail, with the mail's id. A run asks the service once and says by its
/// answer whether the mail is taken, waits for another attempt, or ends.
/// </summary>
internal static class MailSendLayer {
    /// <summary>The name of the messages, and of their queue.</summary>
    public const string Name = "mail.send";

    // About three days in all, so that a weekend without a mail service loses nothing.
    private static readonly TimeSpan[] Delays = [
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4), TimeSpan.FromHours(6)
    ];

    /// <summary>How long an account rests whose key is refused.</summary>
    public static readonly TimeSpan AccountRest = TimeSpan.FromMinutes(5);

    /// <summary>How long an account rests that sent too much, when the service does not say it.</summary>
    public static readonly TimeSpan LimitRest = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan ForbiddenDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMinutes(1);

    /// <summary>The consumer.</summary>
    public static readonly QueueHandlerDescriptor Consumer = new() {
        Name = Name,
        // The record says how a mail ended.
        KeepDead = false, MaxAttempts = 20, RetryDelay = static attempt => Delays[Math.Min(attempt, Delays.Length) - 1],
        // Beside the places of the other queues: a service that does not answer holds a place for more than a minute.
        ExclusiveKeys = true, OwnPlaces = 4,
        OpenAsync = static (_, messages, _) => new ValueTask<object>(new MailSendCall(messages[0].Id, messages[0].Key!)),
        DispatchAsync = static (services, call, ct) => SendAsync(services, (MailSendCall)call, ct),
        WaitsAgainAsync = static (services, wait, ct) => wait.Request is MailSendCall call
            ? call.WaitsAgainAsync(services, ct)
            : ValueTask.CompletedTask,
        EndedAsync = EndedAsync
    };

    public static StoredMessage MessageOf(MailRow mail, MailAccount account, DateTimeOffset dueAt) {
        // The expiry is not the queue's: a mail in doubt may need one more call when its time is over.
        return new StoredMessage { Id = mail.Id, Name = Name, Body = "", DueAt = dueAt, Key = MailAccounts.SendKey(account, mail.Confidential) };
    }

    private static async ValueTask<AppError?> SendAsync(IServiceProvider services, MailSendCall call, CancellationToken ct) {
        var records = services.GetRequiredService<MailRecords>();
        var time = services.GetRequiredService<TimeProvider>();
        if (await records.ReadAsync(call.MailId, ct).ConfigureAwait(false) is not { State: MailState.Waiting } mail) return null;

        call.WasNotTaken = true;
        call.InDoubtBefore = mail.InDoubtSince;
        var account = await services.GetRequiredService<IMailAccounts>().GetAsync(ct).ConfigureAwait(false);
        var isUsable = account is not null && MailRules.Problem(account) is null;
        var transport = isUsable ? services.GetRequiredService<MailTransports>().For(account!, services) : null;
        var isOver = records.Now >= mail.ExpiresAt;

        if (mail.InDoubtSince is { } since) {
            if (isUsable && !mail.IsAt(account!))
                return Ends(call, MailState.Uncertain, MailErrorCodes.Uncertain,
                    $"The mail account at {mail.Service} ({mail.ServiceAccount}) may have the mail, and the host uses another one now.");
            if (transport?.KeyLifetime is { } lifetime && records.Now >= since + lifetime)
                return Ends(call, MailState.Uncertain, MailErrorCodes.Uncertain,
                    "A call got no answer, and the mail service does not know its key any more.");
            // A relay is asked once more: it answers the receipt of a mail it has, and refuses one that is too late.
            if (isOver && transport is { ChecksKeyFirst: false })
                return Ends(call, MailState.Uncertain, MailErrorCodes.Uncertain, "A call got no answer before the mail expired.");
        }
        else if (isOver) return Ends(call, MailState.Expired, MailErrorCodes.Expired, "The mail was not sent before it expired.");

        if (transport is null) {
            var problem = account is null ? "There is no mail account." : MailRules.Problem(account)!;
            account ??= new MailAccount { Service = mail.Service ?? MailService.Own, Name = mail.ServiceAccount ?? "none" };
            return Rests(call, account, AccountRest, MailRestReason.Account, problem);
        }

        var sent = await ToSendAsync(records, mail, account!, ct).ConfigureAwait(false);
        await using (var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)) {
            await services.GetRequiredService<IMessageContext>().EnsureHeldAsync(ct).ConfigureAwait(false);
            if (!await records.BeginCallAsync(mail.Id, account!, sent.From, ct).ConfigureAwait(false)) return null;
            await work.CommitAsync(ct).ConfigureAwait(false);
        }

        // From here on whatever goes wrong leaves the mail in doubt, until the answer says otherwise.
        call.WasNotTaken = false;
        call.Account = account;
        var started = time.GetTimestamp();
        var result = await transport.SendAsync(account!, sent, ct).ConfigureAwait(false);
        call.IsTold = account!.Receipts == MailReceipts.Webhook && ResendReceiver.IsIn(services);
        return Answered(call, account, transport, result, isOver, time.GetElapsedTime(started), services.GetRequiredService<MailRestLog>());
    }

    // The table of plan 0158: what an answer means for the message, the account and the mail.
    private static AppError? Answered(MailSendCall call, MailAccount account, IMailTransport transport, MailSendResult result, bool isOver,
        TimeSpan took, MailRestLog rests) {
        var said = result.Message ?? "The mail service gave no reason.";
        switch (result.Outcome) {
            case MailSendOutcome.Taken:
                rests.Works(account);
                // Of an account that is not from the configuration, or since a change without a restart.
                if (account.Receipts == MailReceipts.Webhook && !call.IsTold) rests.HasNoReceiver(account);
                var receipt = result.Receipt!;
                call.End = new MailEnd(receipt.State is { } state and not MailState.Waiting ? state : MailState.Accepted, receipt.FailureCode,
                    receipt.FailureMessage, receipt,
                    !receipt.IsFinal && receipt.ServiceMailId is not null && account.Receipts != MailReceipts.None);
                return null;

            case MailSendOutcome.Refused:
                rests.Works(account);
                var code = result.Code ?? "refused";
                if (call.InDoubtBefore is not null && !transport.ChecksKeyFirst)
                    return Ends(call, MailState.Uncertain, code, $"An earlier call got no answer, and this one says: {said}");
                return isOver ? Ends(call, MailState.Expired, MailErrorCodes.Expired, said) : Ends(call, MailState.Failed, code, said);

            case MailSendOutcome.KeyReused:
                return Ends(call, MailState.Uncertain, result.Code ?? MailErrorCodes.Uncertain, said);

            case MailSendOutcome.Busy:
                return AppError.RetryAfter(BusyDelay, said);

            // Of the account or of this one mail: the others are not kept back.
            case MailSendOutcome.Forbidden:
                call.WasNotTaken = true;
                return AppError.RetryAfter(ForbiddenDelay, said);

            case MailSendOutcome.AccountRefused:
                call.WasNotTaken = true;
                return Rests(call, account, AccountRest, MailRestReason.Account, said);

            case MailSendOutcome.Limited:
                call.WasNotTaken = true;
                return Rests(call, account, MailCall.RestAsked(result.RetryAfter), MailRestReason.Limit, said);

            case MailSendOutcome.NotReached:
                call.WasNotTaken = true;
                call.Rest = new MailRest(account, MailCall.RestAfter(took), MailRestReason.NoAnswer, said);
                return AppError.Internal(said, MailErrorCodes.NotReached);

            default:
                // Without keys there is no second call to wait for.
                if (transport.KeyLifetime == TimeSpan.Zero) return Ends(call, MailState.Uncertain, MailErrorCodes.Uncertain, said);

                call.Rest = new MailRest(account, MailCall.RestAfter(took), MailRestReason.NoAnswer, said);
                return AppError.Internal(said, MailErrorCodes.NotReached);
        }
    }

    // An error that is not tried again: the message is gone, and the trace and a test see why.
    private static AppError Ends(MailSendCall call, MailState state, string code, string message) {
        call.End = new MailEnd(state, code, message);
        return AppError.BusinessRule(message, code);
    }

    private static AppError Rests(MailSendCall call, MailAccount account, TimeSpan time, MailRestReason reason, string said) {
        call.Rest = new MailRest(account, time, reason, said);
        return AppError.RetryAfter(time, said);
    }

    private static async ValueTask<MailToSend> ToSendAsync(MailRecords records, MailRow mail, MailAccount account, CancellationToken ct) {
        var content = records.ContentOf(mail)
                      ?? throw new InvalidOperationException($"The content of the mail {mail.Id} is gone, and the mail still waits.");
        var files = mail.Confidential ? [] : await records.ReadFilesAsync(mail.Id, ct).ConfigureAwait(false);
        return new MailToSend {
            Id = mail.Id, To = mail.Recipient, From = mail.Sender ?? account.From, ReplyTo = mail.ReplyTo, Subject = content.Subject,
            Text = content.Text, Html = content.Html, Confidential = mail.Confidential, ExpiresAt = mail.ExpiresAt,
            Unsubscribe = mail.Unsubscribe is null ? null : new Uri(mail.Unsubscribe),
            Attachments = [.. files.Where(static file => file.ContentId is null).Select(static file => file.ToFile())],
            InlineImages = [.. files.Where(static file => file.ContentId is not null).Select(static file => new InlineImage(file.ContentId!, file.ToFile()))]
        };
    }

    /// <summary>Writes the end of a mail in the transaction that ends its message, also when no run saw it.</summary>
    private static async ValueTask EndedAsync(IServiceProvider services, MessageEnd end, CancellationToken ct) {
        var records = services.GetRequiredService<MailRecords>();
        var call = end.Request as MailSendCall;
        if (call?.End is not { } learned) {
            if (await records.FindAsync(end.Id, ct).ConfigureAwait(false) is not { State: MailState.Waiting } mail) return;

            var inDoubt = call is { WasNotTaken: true } ? call.InDoubtBefore : mail.InDoubtSince;
            learned = inDoubt is not null
                ? new MailEnd(MailState.Uncertain, MailErrorCodes.Uncertain, end.Error?.Message ?? "A call got no answer.")
                : records.Now >= mail.ExpiresAt
                    ? new MailEnd(MailState.Expired, MailErrorCodes.Expired, "The mail was not sent before it expired.")
                    : end.Outcome == MessageOutcome.Cancelled
                        ? new MailEnd(MailState.Cancelled)
                        : new MailEnd(MailState.Failed, MailErrorCodes.NotReached, end.Error?.Message ?? "No attempt succeeded.");
        }

        await records.EndWaitAsync(end.Id, learned, ct).ConfigureAwait(false);
        if (learned.IsFollowed)
            await services.GetRequiredService<IQueueStore>().EnqueueAsync(MailFollowLayer.MessageOf(end.Id, call!.Account!, call.IsTold, records.Now), ct)
                .ConfigureAwait(false);
    }
}
