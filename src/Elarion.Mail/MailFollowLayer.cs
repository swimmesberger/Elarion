using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary>
/// The consumer of <c>mail.follow</c>: asks the service what became of a mail it took, until that is final (FR-029, FR-030). It never
/// fails: a receipt that cannot be read is asked for again, and after eight days the record says why nobody knows more. For a mail that
/// Resend's webhooks tell of it runs once, after the eight days, and asks nobody.
/// </summary>
internal static class MailFollowLayer {
    /// <summary>The name of the messages.</summary>
    public const string Name = "mail.follow";

    /// <summary>How long a mail is followed after the service took it.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(8);

    private static readonly TimeSpan First = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Last = TimeSpan.FromHours(6);

    // After how much time with the service it is asked for how much later.
    private static readonly (TimeSpan Until, TimeSpan Delay)[] Delays = [
        (TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)), (TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(5)),
        (TimeSpan.FromMinutes(36), TimeSpan.FromMinutes(30)), (TimeSpan.FromHours(2), TimeSpan.FromHours(2))
    ];

    /// <summary>The consumer. It has a queue of its own, so neither its delays nor a rest touch those of the send.</summary>
    public static readonly QueueHandlerDescriptor Consumer = new() {
        Name = Name, KeepDead = false, ExclusiveKeys = true, OwnPlaces = 2,
        OpenAsync = static (_, messages, _) => new ValueTask<object>(new MailFollowCall(Guid.Parse(messages[0].Body), messages[0].Key!)),
        DispatchAsync = static (services, call, ct) => FollowAsync(services, (MailFollowCall)call, ct),
        WaitsAgainAsync = static (services, wait, ct) => wait.Request is MailFollowCall call
            ? call.WaitsAgainAsync(services, ct)
            : ValueTask.CompletedTask,
        EndedAsync = static (services, end, ct) => end.Request is MailFollowCall call
            ? call.EndedAsync(services, end.Error?.Message ?? "The service gave no final receipt.", ct)
            : ValueTask.CompletedTask
    };

    public static StoredMessage MessageOf(Guid mailId, MailAccount account, bool isTold, DateTimeOffset now) {
        // An id of its own: that of the mail belongs to mail.send.
        return new StoredMessage {
            Id = Guid.CreateVersion7(), Name = Name, Body = mailId.ToString("D"), DueAt = now + (isTold ? Longest : First),
            Key = MailAccounts.ReceiptKey(account)
        };
    }

    private static async ValueTask<AppError?> FollowAsync(IServiceProvider services, MailFollowCall call, CancellationToken ct) {
        var records = services.GetRequiredService<MailRecords>();
        if (await records.FindAsync(call.MailId, ct).ConfigureAwait(false)
            is not { FollowEndedAt: null, ServiceMailId: { } serviceMailId, AcceptedAt: { } acceptedAt } mail) return null;

        var now = records.Now;
        var until = acceptedAt + Longest;
        call.Problem = mail.FollowProblem;
        var account = await services.GetRequiredService<IMailAccounts>().GetAsync(ct).ConfigureAwait(false);
        if (now >= until) {
            if (account?.Receipts == MailReceipts.Webhook) call.Problem ??= "No webhook of Resend said what became of the mail.";
            return null;
        }

        if (account is null || MailRules.Problem(account) is not null || !mail.IsAt(account))
            call.Problem = $"The mail account at {mail.Service} ({mail.ServiceAccount}) has the mail, and the host has no such account now.";
        else {
            var time = services.GetRequiredService<TimeProvider>();
            var started = time.GetTimestamp();
            var result = await services.GetRequiredService<MailTransports>().For(account, services).GetReceiptAsync(account, serviceMailId, ct)
                .ConfigureAwait(false);
            call.IsTold = ResendReceiver.Tells(services, account);
            call.Problem = result.Problem;
            call.Receipt = result.Receipt;
            if (result.Receipt is { IsFinal: true }) return null;

            if (result.AccountRests is { } rest)
                call.Rest = rest > TimeSpan.Zero
                    ? new MailRest(account, MailCall.RestAsked(rest), rest == MailSendLayer.AccountRest ? MailRestReason.Account : MailRestReason.Limit, result.Problem!)
                    : new MailRest(account, MailCall.RestAfter(time.GetElapsedTime(started)), MailRestReason.NoAnswer, result.Problem!);
            if (result.MayNotRead) services.GetRequiredService<MailRestLog>().MayNotRead(account, result.Problem!);
        }

        var delay = (call.Receipt?.State ?? mail.State) == MailState.Uncertain ? Last : DelayAfter(now - acceptedAt);
        return AppError.RetryAfter(delay < until - now ? delay : until - now, call.Problem ?? "The mail service has the mail, and its end is not known yet.");
    }

    private static TimeSpan DelayAfter(TimeSpan age) {
        foreach (var (until, delay) in Delays)
            if (age < until)
                return delay;
        return Last;
    }
}
