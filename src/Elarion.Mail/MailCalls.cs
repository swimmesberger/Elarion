using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Queues;
using Elarion.CommitNotices;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary>
/// What one run of a message learned. The queue gives it back in the transaction that ends the message or lets it wait, so a run that
/// lost its message to another worker writes nothing.
/// </summary>
internal abstract class MailCall(Guid mailId, string key) {
    public Guid MailId { get; } = mailId;

    /// <summary>The key of the message, which the account rests with.</summary>
    public string Key { get; } = key;

    /// <summary>How long the account rests, and why.</summary>
    public MailRest? Rest { get; set; }

    /// <summary>Whether webhooks tell this host what becomes of the mail, so nobody has to ask.</summary>
    public bool IsTold { get; set; }

    /// <summary>Lets the account rest: no message with the key begins before, on any node.</summary>
    protected async ValueTask RestAsync(IServiceProvider services, string queue, CancellationToken ct) {
        if (Rest is not { } rest) return;

        var until = services.GetRequiredService<TimeProvider>().GetUtcNow() + rest.Time;
        await services.GetRequiredService<IQueueControl>().HoldKeyAsync(queue, Key, until, rest.Said, ct).ConfigureAwait(false);
        services.GetRequiredService<CommitNotice>().AfterCommit(services.GetRequiredService<ISqlSession>(),
            () => services.GetRequiredService<MailRestLog>().Rests(rest.Account, rest.Reason, rest.Said, until));
    }

    /// <summary>How long an account rests that was not reached or did not answer: as long as the call took.</summary>
    public static TimeSpan RestAfter(TimeSpan call) {
        return TimeSpan.FromSeconds(Math.Clamp(call.TotalSeconds, 10, 300));
    }

    /// <summary>What a service asks for with a <c>429</c>, an hour at most.</summary>
    public static TimeSpan RestAsked(TimeSpan? asked) {
        return TimeSpan.FromSeconds(Math.Clamp((asked ?? MailSendLayer.LimitRest).TotalSeconds, 1, 3600));
    }
}

/// <param name="Account">Who rests.</param>
/// <param name="Time">How long.</param>
/// <param name="Reason">Why.</param>
/// <param name="Said">The same in words.</param>
internal sealed record MailRest(MailAccount Account, TimeSpan Time, MailRestReason Reason, string Said);

/// <summary>One run of <c>mail.send</c>.</summary>
internal sealed class MailSendCall(Guid mailId, string key) : MailCall(mailId, key) {
    /// <summary>How the mail ends, or that a service has it; <see langword="null"/> while it waits.</summary>
    public MailEnd? End { get; set; }

    /// <summary>Whether the call certainly did not hand the mail over, so that it is as much in doubt as before.</summary>
    public bool WasNotTaken { get; set; }

    /// <summary>Since when it was in doubt before the call.</summary>
    public DateTimeOffset? InDoubtBefore { get; set; }

    /// <summary>The account that took it.</summary>
    public MailAccount? Account { get; set; }

    public async ValueTask WaitsAgainAsync(IServiceProvider services, CancellationToken ct) {
        if (WasNotTaken) await services.GetRequiredService<MailRecords>().RestoreDoubtAsync(MailId, InDoubtBefore, ct).ConfigureAwait(false);
        await RestAsync(services, MailSendLayer.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>One run of <c>mail.follow</c>.</summary>
internal sealed class MailFollowCall(Guid mailId, string key) : MailCall(mailId, key) {
    /// <summary>What the service said.</summary>
    public MailReceipt? Receipt { get; set; }

    /// <summary>Why the receipt could not be read.</summary>
    public string? Problem { get; set; }

    public async ValueTask WaitsAgainAsync(IServiceProvider services, CancellationToken ct) {
        await WriteAsync(services, ct).ConfigureAwait(false);
        await RestAsync(services, MailFollowLayer.Name, ct).ConfigureAwait(false);
    }

    public async ValueTask EndedAsync(IServiceProvider services, string? why, CancellationToken ct) {
        await WriteAsync(services, ct).ConfigureAwait(false);
        await services.GetRequiredService<MailRecords>()
            .EndFollowAsync(MailId, Receipt is { IsFinal: true } ? null : Problem ?? why, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteAsync(IServiceProvider services, CancellationToken ct) {
        var records = services.GetRequiredService<MailRecords>();
        if (Receipt is { } receipt) await records.ApplyReceiptAsync(MailId, receipt, ct).ConfigureAwait(false);
        // Seen by chance: a poll ends with the delivery, so an application must not wait for it (FR-035). One that is told of complaints hears of
        // each: a mail from before the change of the setting is still asked for, and the first who sees it counts.
        if (Receipt is { Complained: true }) await records.NoteComplaintAsync(MailId, IsTold, ct).ConfigureAwait(false);
        await records.NoteProblemAsync(MailId, Problem, ct).ConfigureAwait(false);
    }
}
