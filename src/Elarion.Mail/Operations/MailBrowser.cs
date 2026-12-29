using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Paging;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail.Operations;

/// <summary>
/// What the module's operations read, limited to the caller's tenant when it is in one (FR-049). Newest first is by id: it is minted when
/// the mail is enqueued, and the primary key serves a list without a filter.
/// </summary>
[UsesCapability(ElarionCapability.Mail)]
internal sealed class MailBrowser(ISqlSession session, MailRecords records, IQueueStore queue, IQueueControl control, IServiceProvider services) {
    private static readonly SqlSortMap<MailListRow> NewestFirst = SqlSortMap<MailListRow>
        .CreateBuilder("newest", MailListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>
    /// Why the caller reaches no mail (FR-049): under a store per tenant the application's own store has none, so a call in no tenant
    /// has nothing to read, and elsewhere a caller in no tenant needs the permission for the mails of all.
    /// </summary>
    public AppError? TenantMissing() {
        return TenantLabel.Read(services) is null && services.GetService<IStoreLoop>() is not null
            ? AppError.Forbidden("The mails are in the stores of the tenants. Call this in a tenant.", MailOperationErrors.TenantRequired)
            : NoTenantCaller.Refuse(services, MailModule.AllTenants, "see or change the mails of all tenants", MailOperationErrors.TenantRequired);
    }

    public async Task<MailPage> ListAsync(ListMails query, CancellationToken ct) {
        var page = await session.QueryKeysetPageAsync($"{MailListRow.Select} WHERE {Matching(query.Filter)}", query, NewestFirst, null,
                MailModule.MaxPageSize, ct)
            .ConfigureAwait(false);
        return new MailPage {
            Items = await DescribeAsync(page.Items, ct).ConfigureAwait(false), StartCursor = page.StartCursor, EndCursor = page.EndCursor,
            HasNext = page.HasNext, HasPrevious = page.HasPrevious
        };
    }

    public async Task<MailDetails?> FindAsync(Guid id, CancellationToken ct) {
        var label = TenantLabel.Matches(TenantLabel.Read(services));
        if (await session.QueryFirstOrDefaultAsync<MailListRow>($"{MailListRow.Select} WHERE id = {id}{label}", ct).ConfigureAwait(false) is not { } listed
            || await records.ReadAsync(id, ct).ConfigureAwait(false) is not { } mail) return null;

        // Without the files themselves, which are megabytes.
        var files = await session.QueryAsync<MailFileListRow>(
                $"""
                 SELECT file_name, content_type, content_id, size, sha256, content IS NULL AS is_deleted
                 FROM {MailFileRow.Table} WHERE mail_id = {id} ORDER BY position
                 """, ct)
            .ConfigureAwait(false);
        var again = await records.FindAgainAsync(id, ct).ConfigureAwait(false);
        return new MailDetails {
            Mail = (await DescribeAsync([listed], ct).ConfigureAwait(false))[0], Sender = mail.Sender, ReplyTo = mail.ReplyTo, Text = mail.Text,
            Html = mail.Html, Unsubscribe = mail.Unsubscribe, OnceKey = mail.OnceKey, AgainOf = mail.AgainOf, SentAgainAs = again?.Id,
            Service = mail.Service, ServiceAccount = mail.ServiceAccount, ServiceMailId = mail.ServiceMailId, FollowProblem = mail.FollowProblem,
            IsFollowed = mail is { ServiceMailId: not null, FollowEndedAt: null },
            CanBeSentAgain = again is null && !mail.Confidential && MailRecords.CanBeSentAgain(mail.State) && files.All(static file => !file.IsDeleted),
            Files = [
                .. files.Select(static file => new MailFile {
                    FileName = file.FileName, ContentType = file.ContentType, Size = file.Size, Sha256 = file.Sha256, ContentId = file.ContentId,
                    IsDeleted = file.IsDeleted
                })
            ]
        };
    }

    private SqlStatement Matching(MailFilter? filter) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}");
        if (filter?.State is { } state) where += new SqlStatement($" AND state = {state}");
        if (filter?.Recipient is { Length: > 0 } recipient) where += new SqlStatement($" AND lower(recipient) = lower({recipient.Trim()})");
        if (filter?.CreatedFrom is { } from) where += new SqlStatement($" AND created_at >= {from.ToUniversalTime()}");
        if (filter?.CreatedBefore is { } before) where += new SqlStatement($" AND created_at < {before.ToUniversalTime()}");
        return where;
    }

    private async Task<IReadOnlyList<MailSummary>> DescribeAsync(IReadOnlyList<MailListRow> rows, CancellationToken ct) {
        var waits = await WaitsAsync(rows, ct).ConfigureAwait(false);
        return [
            .. rows.Select(row => new MailSummary {
                Id = row.Id, State = row.State, Recipient = row.Recipient, Subject = row.Subject, Confidential = row.Confidential,
                CreatedAt = row.CreatedAt, ExpiresAt = row.ExpiresAt, AcceptedAt = row.AcceptedAt, EndedAt = row.EndedAt,
                ComplainedAt = row.ComplainedAt, FailureCode = row.FailureCode, FailureMessage = row.FailureMessage, TraceId = row.TraceId,
                Wait = waits.GetValueOrDefault(row.Id)
            })
        ];
    }

    // The queue knows when a mail is tried next, and why its account rests (FR-025).
    private async Task<Dictionary<Guid, MailWait>> WaitsAsync(IReadOnlyList<MailListRow> rows, CancellationToken ct) {
        var waiting = rows.Where(static row => row.State == MailState.Waiting).ToDictionary(static row => row.Id);
        if (waiting.Count == 0) return [];

        var messages = await queue.FindAsync(waiting.Keys, ct).ConfigureAwait(false);
        var keys = messages.Select(static message => message.Key).OfType<string>().Distinct().Select(static key => (MessageKey)key).ToArray();
        var held = (await control.FindHeldKeysAsync(MailSendLayer.Name, keys, ct).ConfigureAwait(false)).ToDictionary(static key => key.Key.Text);
        return messages.ToDictionary(static message => message.Id, message => {
            var hold = message.Key is null ? null : held.GetValueOrDefault(message.Key);
            return new MailWait {
                Until = hold is not null && hold.Until > message.DueAt ? hold.Until : message.DueAt, Attempts = message.Attempts,
                Reason = hold?.Reason ?? message.Postponement?.Reason ?? message.Error?.Message, OfAccount = hold is not null,
                InDoubtSince = waiting[message.Id].InDoubtSince
            };
        });
    }
}

/// <summary>What a list shows of a mail.</summary>
[SqlRecord("elarion_mails")]
internal sealed partial record MailListRow {
    [SqlKey] public required Guid Id { get; init; }

    public required MailState State { get; init; }

    public required string Recipient { get; init; }

    public string? Subject { get; init; }

    public required bool Confidential { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? AcceptedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public DateTimeOffset? ComplainedAt { get; init; }

    public DateTimeOffset? InDoubtSince { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureMessage { get; init; }

    public string? TraceId { get; init; }
}

/// <summary>A file of a mail, without its content.</summary>
[SqlRecord]
internal sealed partial record MailFileListRow {
    public required string FileName { get; init; }

    public required string ContentType { get; init; }

    public string? ContentId { get; init; }

    public required int Size { get; init; }

    public required string Sha256 { get; init; }

    public required bool IsDeleted { get; init; }
}
