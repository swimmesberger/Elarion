using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.CommitNotices;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Mail;

/// <summary>
/// The records of the mails on the scope's session, and the one place that changes a state (FR-033, FR-034): it deletes what a mail in
/// that state may not keep, publishes that it did not arrive, and counts it.
/// </summary>
/// <remarks>Every transaction changes the message first and the record second, so two of them never wait for each other.</remarks>
internal sealed class MailRecords(
    ISqlSession session,
    TimeProvider time,
    CommitNotice notice,
    IServiceProvider services,
    ILogger<MailRecords> logger) {
    // Not every column: the content of a mail is large.
    private static readonly SqlStatement StateColumns = SqlStatement.Verbatim(MailStateRowSqlMapper.Columns.All);

    /// <summary>What binds the protected content of a mail to it.</summary>
    public static string PurposeOf(Guid id) {
        return $"elarion.mail.content/{id:D}";
    }

    public DateTimeOffset Now => MailRules.Microseconds(time.GetUtcNow());

    /// <summary>Writes a mail; false, and nothing is written, when another one has its once-key or sends the same mail again.</summary>
    public async Task<bool> InsertAsync(MailRow row, IReadOnlyList<MailFileRow> files, CancellationToken ct) {
        var inserted = await session.ExecuteAsync(
                $"""
                 INSERT INTO {MailRow.Table}
                     (id, tenant_id, state, recipient, sender, reply_to, subject, text, html, protected_content, confidential, unsubscribe,
                      once_key, again_of, trace_id, created_at, expires_at)
                 VALUES ({row.Id}, {row.TenantId}, {row.State}, {row.Recipient}, {row.Sender}, {row.ReplyTo}, {row.Subject}, {row.Text}, {row.Html},
                      {row.ProtectedContent?.Stored}, {row.Confidential}, {row.Unsubscribe}, {row.OnceKey}, {row.AgainOf}, {row.TraceId},
                      {row.CreatedAt}, {row.ExpiresAt})
                 ON CONFLICT DO NOTHING
                 """, ct)
            .ConfigureAwait(false);
        if (inserted == 0) return false;

        foreach (var file in files) await session.InsertAsync(file, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The mail that holds a once-key (FR-007).</summary>
    public Task<MailStateRow?> FindHolderAsync(string? tenantId, string onceKey, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<MailStateRow>(
            $"""
             {MailStateRow.Select}
             WHERE coalesce(tenant_id, '') = {tenantId ?? ""} AND once_key = {onceKey}
               AND state NOT IN ('Failed', 'Expired', 'Bounced', 'Cancelled')
             """, ct);
    }

    /// <summary>The mail that sends this one again; there is one at most.</summary>
    public Task<MailStateRow?> FindAgainAsync(Guid id, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<MailStateRow>($"{MailStateRow.Select} WHERE again_of = {id}", ct);
    }

    public Task<MailRow?> ReadAsync(Guid id, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<MailRow>($"{MailRow.Select} WHERE id = {id}", ct);
    }

    public Task<List<MailFileRow>> ReadFilesAsync(Guid id, CancellationToken ct) {
        return session.QueryAsync<MailFileRow>($"{MailFileRow.Select} WHERE mail_id = {id} ORDER BY position", ct);
    }

    /// <summary>What is known of mails, of the caller's tenant only when it is in one.</summary>
    public Task<List<MailStateRow>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) {
        return session.QueryAsync<MailStateRow>(
            $"{MailStateRow.Select} WHERE id IN {ids}{TenantLabel.Matches(TenantLabel.Read(services))} ORDER BY id", ct);
    }

    public Task<MailStateRow?> FindAsync(Guid id, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<MailStateRow>(
            $"{MailStateRow.Select} WHERE id = {id}{TenantLabel.Matches(TenantLabel.Read(services))}", ct);
    }

    /// <summary>
    /// Notes before a call that the account may have the mail from now on, and fixes the sender where the enqueue had none. False when the
    /// mail does not wait any more.
    /// </summary>
    public async Task<bool> BeginCallAsync(Guid id, MailAccount account, string? sender, CancellationToken ct) {
        return await session.ExecuteAsync(
                $"""
                 UPDATE {MailRow.Table}
                 SET in_doubt_since = coalesce(in_doubt_since, {Now}), service = {account.Service}, service_address = {MailAccounts.AddressOf(account)},
                     service_account = {account.Name}, sender = coalesce(sender, {sender})
                 WHERE id = {id} AND state = 'Waiting'
                 """, ct)
            .ConfigureAwait(false) > 0;
    }

    /// <summary>The call certainly did not hand the mail over: what an earlier one left open is as it was.</summary>
    public Task RestoreDoubtAsync(Guid id, DateTimeOffset? before, CancellationToken ct) {
        return session.ExecuteAsync($"UPDATE {MailRow.Table} SET in_doubt_since = {before} WHERE id = {id} AND state = 'Waiting'", ct);
    }

    /// <summary>Ends the wait of a mail: a service has it, or it is never sent. Nothing changes for one that does not wait.</summary>
    public async Task EndWaitAsync(Guid id, MailEnd end, CancellationToken ct) {
        var now = Now;
        var isEnd = IsEnd(end.State);
        var isTaken = end.Receipt is not null;
        // A captured mail is with nobody else, and a test reads it.
        var content = end.State == MailState.Captured ? SqlStatement.Empty : SqlStatement.Verbatim(", protected_content = NULL");
        var row = await session.QueryFirstOrDefaultAsync<MailStateRow>(
                $"""
                 UPDATE {MailRow.Table}
                 SET state = {end.State}, in_doubt_since = NULL, service_mail_id = {end.Receipt?.ServiceMailId},
                     accepted_at = {(isTaken ? now : (DateTimeOffset?)null)}, ended_at = {(isEnd ? now : (DateTimeOffset?)null)},
                     follow_ended_at = {(isTaken && !end.IsFollowed ? now : (DateTimeOffset?)null)},
                     failure_code = {end.Code}, failure_message = {end.Message}{content}
                 WHERE id = {id} AND state = 'Waiting'
                 RETURNING {StateColumns}
                 """, ct)
            .ConfigureAwait(false);
        if (row is null) return;

        if (end.State is MailState.Cancelled or MailState.Delivered || (end.State is MailState.Sent or MailState.Accepted && !end.IsFollowed))
            await DropFilesAsync(id, ct).ConfigureAwait(false);
        await ToldAsync(row, ct).ConfigureAwait(false);
        if (end.Receipt is { Complained: true }) await NoteComplaintAsync(id, true, ct).ConfigureAwait(false);
    }

    /// <summary>What a receipt says of a mail the service has. The state only moves forward, so old news changes nothing.</summary>
    public async Task ApplyReceiptAsync(Guid id, MailReceipt receipt, CancellationToken ct) {
        // Two webhooks of a mail can be handled at once. The one that comes second looks again: its state may still be the later one, and
        // each round is a step forward of the other, so there are few.
        while (receipt.State is { } state) {
            var before = await session.QueryFirstOrDefaultAsync<MailStateRow>($"{MailStateRow.Select} WHERE id = {id}", ct).ConfigureAwait(false);
            if (before is null) return;
            if (!MayBecome(before.State, state)) return;

            var row = await session.QueryFirstOrDefaultAsync<MailStateRow>(
                    $"""
                     UPDATE {MailRow.Table}
                     SET state = {state}, ended_at = {(IsEnd(state) ? Now : (DateTimeOffset?)null)}, failure_code = {receipt.FailureCode},
                         failure_message = {receipt.FailureMessage}
                     WHERE id = {id} AND state = {before.State}
                     RETURNING {StateColumns}
                     """, ct)
                .ConfigureAwait(false);
            if (row is null) continue;

            // An uncertain mail was told of already; what it becomes is for whoever asks.
            if (before.State == MailState.Uncertain) notice.AfterCommit(session, () => MailTelemetry.RecordEnded(state));
            else await ToldAsync(row, ct).ConfigureAwait(false);
            if (state == MailState.Delivered || (state == MailState.Sent && receipt.IsFinal)) await DropFilesAsync(id, ct).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>The recipient marked the mail as spam (FR-035). The first time counts, and <paramref name="tells"/> publishes it.</summary>
    public async Task NoteComplaintAsync(Guid id, bool tells, CancellationToken ct) {
        var row = await session.QueryFirstOrDefaultAsync<MailStateRow>(
                $"""
                 UPDATE {MailRow.Table} SET complained_at = {Now} WHERE id = {id} AND complained_at IS NULL
                 RETURNING {StateColumns}
                 """, ct)
            .ConfigureAwait(false);
        if (row is null || !tells) return;

        notice.AfterCommit(session, () => logger.LogWarning("The recipient of the mail {MailId} marked it as spam.", id));
        if (services.GetService<IIntegrationEventBus>() is { } bus)
            await bus.PublishAsync(new MailComplained { MailId = row.Id, OnceKey = row.OnceKey }, ct).ConfigureAwait(false);
    }

    /// <summary>The mails that have an id at a service, of the caller's tenant only when it is in one.</summary>
    public Task<List<MailStateRow>> FindAtServiceAsync(MailService service, string serviceMailId, CancellationToken ct) {
        return session.QueryAsync<MailStateRow>(
            $"""
             {MailStateRow.Select}
             WHERE service_mail_id = {serviceMailId} AND service = {service}{TenantLabel.Matches(TenantLabel.Read(services))} ORDER BY id
             """, ct);
    }

    /// <summary>Whether a service may have a mail whose id there is not known, from a call that began before <paramref name="before"/>.</summary>
    public async Task<bool> IsAnyInDoubtAsync(MailService service, DateTimeOffset before, CancellationToken ct) {
        return await session.QueryFirstOrDefaultAsync<MailStateRow>(
                $"""
                 {MailStateRow.Select}
                 WHERE in_doubt_since <= {before} AND service = {service}{TenantLabel.Matches(TenantLabel.Read(services))} LIMIT 1
                 """, ct)
            .ConfigureAwait(false) is not null;
    }

    /// <summary>Notes why the last receipt could not be read, or that it was.</summary>
    public Task NoteProblemAsync(Guid id, string? problem, CancellationToken ct) {
        return session.ExecuteAsync(
            $"UPDATE {MailRow.Table} SET follow_problem = {problem} WHERE id = {id} AND follow_ended_at IS NULL", ct);
    }

    /// <summary>Nobody asks for the receipt any more. The files stay only with a mail that can be sent again.</summary>
    public async Task EndFollowAsync(Guid id, string? problem, CancellationToken ct) {
        var row = await session.QueryFirstOrDefaultAsync<MailStateRow>(
                $"""
                 UPDATE {MailRow.Table} SET follow_ended_at = {Now}, follow_problem = {problem} WHERE id = {id} AND follow_ended_at IS NULL
                 RETURNING {StateColumns}
                 """, ct)
            .ConfigureAwait(false);
        if (row is not null && !CanBeSentAgain(row.State)) await DropFilesAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What a person found out about an uncertain mail (FR-053), or <see langword="null"/> when it is not uncertain. Nobody asks the
    /// service any more. It is no event, as nothing is that an uncertain mail becomes.
    /// </summary>
    public async Task<MailState?> SettleAsync(Guid id, bool wasSent, CancellationToken ct) {
        var (state, code, message) = wasSent
            ? (MailState.Sent, (string?)null, (string?)null)
            : (MailState.Failed, MailErrorCodes.SettledAsNotSent, "A person settled that the mail was not sent.");
        var now = Now;
        var changed = await session.ExecuteAsync(
                $"""
                 UPDATE {MailRow.Table}
                 SET state = {state}, ended_at = {now}, failure_code = {code}, failure_message = {message},
                     follow_ended_at = coalesce(follow_ended_at, {now})
                 WHERE id = {id} AND state = 'Uncertain'{TenantLabel.Matches(TenantLabel.Read(services))}
                 """, ct)
            .ConfigureAwait(false);
        if (changed == 0) return null;

        if (wasSent) await DropFilesAsync(id, ct).ConfigureAwait(false);
        notice.AfterCommit(session, () => MailTelemetry.RecordEnded(state));
        return state;
    }

    public Task DropFilesAsync(Guid id, CancellationToken ct) {
        return session.ExecuteAsync($"UPDATE {MailFileRow.Table} SET content = NULL WHERE mail_id = {id} AND content IS NOT NULL", ct);
    }

    /// <summary>Opens the content of a mail, confidential or not; <see langword="null"/> once it was deleted.</summary>
    public MailContent? ContentOf(MailRow row) {
        if (!row.Confidential) return new MailContent(row.Subject ?? "", row.Text, row.Html);
        if (row.ProtectedContent is not { } content) return null;

        var plain = services.GetRequiredService<IColumnProtector>().Unprotect(PurposeOf(row.Id), content).Plaintext;
        return System.Text.Json.JsonSerializer.Deserialize(plain, MailStoredJson.Default.MailContent);
    }

    public static bool CanBeSentAgain(MailState state) {
        return state is MailState.Failed or MailState.Expired or MailState.Bounced;
    }

    private static bool IsEnd(MailState state) {
        return state is not (MailState.Waiting or MailState.Accepted);
    }

    private static bool IsUndelivered(MailState state) {
        return state is MailState.Bounced or MailState.Failed or MailState.Expired or MailState.Uncertain;
    }

    // Accepted, Sent, Delivered, then an end that is none. Only what the service itself did not know can become better.
    private static bool MayBecome(MailState from, MailState to) {
        return from == MailState.Uncertain
            ? to is MailState.Sent or MailState.Delivered or MailState.Bounced or MailState.Failed or MailState.Expired
            : from is MailState.Accepted or MailState.Sent or MailState.Delivered && RankOf(to) > RankOf(from);
    }

    private static int RankOf(MailState state) {
        return state switch {
            MailState.Accepted => 1,
            MailState.Sent => 2,
            MailState.Delivered => 3,
            MailState.Bounced or MailState.Failed or MailState.Expired or MailState.Uncertain => 4,
            _ => 0
        };
    }

    private async ValueTask ToldAsync(MailStateRow row, CancellationToken ct) {
        if (IsEnd(row.State))
            notice.AfterCommit(session, () => {
                MailTelemetry.RecordEnded(row.State);
                if (IsUndelivered(row.State))
                    logger.LogWarning("The mail {MailId} is {State}: {Code} {Message}", row.Id, row.State, row.FailureCode, row.FailureMessage);
            });
        // A host whose modules consume the event has a bus: it does not start without one.
        if (IsUndelivered(row.State) && services.GetService<IIntegrationEventBus>() is { } bus)
            await bus.PublishAsync(new MailUndelivered { MailId = row.Id, State = row.State, FailureCode = row.FailureCode, OnceKey = row.OnceKey }, ct)
                .ConfigureAwait(false);
    }
}

/// <summary>How the wait of a mail ends.</summary>
/// <param name="State">Its state.</param>
/// <param name="Code">Why it did not arrive.</param>
/// <param name="Message">The same in words.</param>
/// <param name="Receipt">The receipt of the service that took it.</param>
/// <param name="IsFollowed">Whether somebody asks for its receipt from now on.</param>
internal sealed record MailEnd(MailState State, string? Code = null, string? Message = null, MailReceipt? Receipt = null, bool IsFollowed = false);
