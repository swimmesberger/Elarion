using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.AmbientTenant;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Mail;

/// <summary>
/// The webhook receiver <c>resend</c> (spec 0158, FR-031; spec 0160, FR-021): what Resend tells of a mail moves its state by the rule of
/// the poll. It is declared by hand and not with an attribute, since a host has it only with <see cref="MailReceipts.Webhook"/>.
/// </summary>
internal static class ResendReceiver {
    /// <summary>The name of the receiver, a part of its URL.</summary>
    public const string Name = "resend";

    /// <summary>The queue its webhooks wait in.</summary>
    public const string QueueName = WebhookReceiverAttribute.QueuePrefix + Name;

    private const string EventPrefix = "email.";

    private static readonly TimeSpan UnknownDelay = TimeSpan.FromMinutes(1);

    // The node that took the webhook and the one that sends the mail have two clocks.
    private static readonly TimeSpan ClockDifference = TimeSpan.FromMinutes(1);

    public static readonly WebhookReceiverDescriptor Receiver = new() {
        Name = Name, Module = "Mail", Type = typeof(MailNews),
        // Only what moves a state is stored: the body has the recipient and the subject.
        EnqueueAsync = static async (services, webhook, ct) => {
            if (Read(webhook) is { } news)
                await services.GetRequiredService<IQueueStore>().EnqueueAsync(new StoredMessage {
                    Id = Guid.CreateVersion7(), Name = QueueName, Body = JsonSerializer.Serialize(news, MailStoredJson.Default.MailNews)
                }, ct).ConfigureAwait(false);
        }
    };

    public static readonly QueueHandlerDescriptor Consumer = new() {
        Name = QueueName,
        OpenAsync = static (_, messages, _) =>
            new ValueTask<object>(new MailNewsCall(JsonSerializer.Deserialize(messages[0].Body, MailStoredJson.Default.MailNews)!)),
        DispatchAsync = static (services, call, ct) => FindAsync(services, (MailNewsCall)call, ct),
        EndedAsync = static (services, end, ct) => end is { Outcome: MessageOutcome.Done, Request: MailNewsCall call }
            ? ApplyAsync(services, call, ct)
            : ValueTask.CompletedTask
    };

    /// <summary>Whether this host takes the webhooks of Resend.</summary>
    public static bool IsIn(IServiceProvider services) {
        return services.GetService<IWebhookReceivers>()?.All.Any(static receiver => receiver.Type == typeof(MailNews)) == true;
    }

    /// <summary>Whether webhooks tell this host what becomes of the mails of an account, so nobody has to ask.</summary>
    public static bool Tells(IServiceProvider services, MailAccount account) {
        return account.Receipts == MailReceipts.Webhook && IsIn(services);
    }

    /// <summary>What a webhook says of a mail, or <see langword="null"/> for one that says nothing the package knows.</summary>
    public static MailNews? Read(ReceivedWebhook webhook) {
        // Resend tells of domains, contacts and received mails as well, when somebody selects them there.
        if (!webhook.Type.StartsWith(EventPrefix, StringComparison.Ordinal)) return null;

        var word = webhook.Type[EventPrefix.Length..];
        if (MailReceiptReader.OfResend(word) is null) return null;

        using var body = Parse(webhook.Body);
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object || HttpMailTransport.TextOf(data, "email_id") is not { } id) return null;

        return new MailNews(id, word, ReasonOf(data, word), webhook.ReceivedAt);
    }

    private static JsonDocument? Parse(string body) {
        try {
            return JsonDocument.Parse(body);
        }
        catch (JsonException) {
            return null;
        }
    }

    // {"bounce":{"type":"Permanent","subType":"Suppressed","message":"…"}}, {"failed":{"reason":"…"}}, {"suppressed":{"type":"…","message":"…"}}
    private static string? ReasonOf(JsonElement data, string word) {
        if (!data.TryGetProperty(word == "bounced" ? "bounce" : word, out var details) || details.ValueKind != JsonValueKind.Object) return null;

        var kind = string.Join(", ", new[] { HttpMailTransport.TextOf(details, "type"), HttpMailTransport.TextOf(details, "subType") }.OfType<string>());
        var said = HttpMailTransport.TextOf(details, "message") ?? HttpMailTransport.TextOf(details, "reason");
        var reason = kind.Length == 0 ? said : said is null ? kind : $"{kind}: {said}";
        return reason is null ? null : HttpMailTransport.OneLine(reason);
    }

    private static async ValueTask<AppError?> FindAsync(IServiceProvider services, MailNewsCall call, CancellationToken ct) {
        var records = services.GetRequiredService<MailRecords>();
        // In this order: a mail leaves the doubt in the transaction that writes its id at Resend, so one that is not in doubt any more is
        // found by its id. One whose call began after the webhook arrived is not the one it tells of.
        var mayBeInDoubt = await records.IsAnyInDoubtAsync(MailService.Resend, call.News.ReceivedAt + ClockDifference, ct).ConfigureAwait(false);
        call.Mails = await records.FindAtServiceAsync(MailService.Resend, call.News.ServiceMailId, ct).ConfigureAwait(false);
        return call.Mails.Count == 0 && mayBeInDoubt
            ? AppError.RetryAfter(UnknownDelay, "No mail has this id at Resend, and one whose answer was lost may be it.")
            : null;
    }

    // In the transaction that ends the message, so news is neither lost nor told twice.
    private static async ValueTask ApplyAsync(IServiceProvider services, MailNewsCall call, CancellationToken ct) {
        var (state, isFinal) = MailReceiptReader.OfResend(call.News.Word)!.Value;
        var receipt = new MailReceipt {
            ServiceMailId = call.News.ServiceMailId, State = state, IsFinal = isFinal, Complained = call.News.Word == "complained",
            FailureCode = state is MailState.Bounced or MailState.Failed ? call.News.Word : null, FailureMessage = call.News.Reason
        };
        var records = services.GetRequiredService<MailRecords>();
        foreach (var mail in call.Mails) {
            // One secret can stand for the account of all tenants, and what is published belongs to the tenant of the mail.
            using var tenant = TenantLabel.Enter(services, mail.TenantId);
            await records.ApplyReceiptAsync(mail.Id, receipt, ct).ConfigureAwait(false);
            if (receipt.Complained) await records.NoteComplaintAsync(mail.Id, true, ct).ConfigureAwait(false);
            if (isFinal) await records.EndFollowAsync(mail.Id, null, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>What Resend said of a mail, as it waits in the queue.</summary>
/// <param name="ServiceMailId">The mail's id at Resend.</param>
/// <param name="Word">What happened, in the words of <c>last_event</c>.</param>
/// <param name="Reason">Why it did not arrive.</param>
/// <param name="ReceivedAt">When the webhook arrived.</param>
internal sealed record MailNews(string ServiceMailId, string Word, string? Reason, DateTimeOffset ReceivedAt);

/// <summary>One run of the receiver.</summary>
internal sealed class MailNewsCall(MailNews news) {
    public MailNews News { get; } = news;

    /// <summary>The mails it is about: one, unless a service gives an id twice.</summary>
    public IReadOnlyList<MailStateRow> Mails { get; set; } = [];
}
