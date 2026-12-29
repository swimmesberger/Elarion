using Elarion.Abstractions.Mail;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary>What the fixture of a test reads of the mails (FR-044).</summary>
internal sealed class MailTestSupport(CaptureTransport capture) : IMailTestSupport {
    /// <inheritdoc />
    public async Task<IReadOnlyList<MailListing>> ListAsync(IServiceProvider scope, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        var records = scope.GetRequiredService<MailRecords>();
        var rows = await scope.GetRequiredService<ISqlSession>().QueryAsync<MailRow>($"{MailRow.Select} ORDER BY id", ct).ConfigureAwait(false);
        var mails = new List<MailListing>(rows.Count);
        foreach (var row in rows) {
            var files = await records.ReadFilesAsync(row.Id, ct).ConfigureAwait(false);
            // A file whose content was deleted is not sent again, and the mail without it is another one.
            mails.Add(new MailListing(row.ToInfo(),
                records.ContentOf(row) is not { } content || files.Any(static file => file.Content is null)
                    ? null
                    : new OutgoingMail {
                        To = row.Recipient, Subject = content.Subject, Text = content.Text, Html = content.Html, ReplyTo = row.ReplyTo,
                        Unsubscribe = row.Unsubscribe is null ? null : new Uri(row.Unsubscribe), Confidential = row.Confidential,
                        Attachments = [.. files.Where(static file => file.ContentId is null).Select(static file => file.ToFile())],
                        InlineImages = [
                            .. files.Where(static file => file.ContentId is not null).Select(static file => new InlineImage(file.ContentId!, file.ToFile()))
                        ]
                    },
                row.OnceKey));
        }

        return mails;
    }

    /// <inheritdoc />
    public void AnswerNext(MailTestAnswer answer) {
        ArgumentNullException.ThrowIfNull(answer);
        capture.AnswerNext(answer);
    }
}
