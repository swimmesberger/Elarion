using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Queues;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Webhooks;

/// <summary>
/// The consumer of <c>webhooks.deliver</c> (ADR-0312): one message for each delivery, with its id, and the endpoint as the key, so an
/// endpoint gets one call at a time and rests as a whole.
/// </summary>
internal static class WebhookDeliverLayer {
    /// <summary>The name of the messages, and of their queue.</summary>
    public const string Name = "webhooks.deliver";

    /// <summary>The tenth attempt is about three days after the first, so a weekend without the server loses nothing.</summary>
    public const int MaxAttempts = 10;

    private static readonly TimeSpan[] Delays = [
        TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(5),
        TimeSpan.FromHours(10), TimeSpan.FromHours(14), TimeSpan.FromHours(20), TimeSpan.FromHours(24)
    ];

    private static readonly TimeSpan FirstRest = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestRest = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestAsked = TimeSpan.FromHours(1);

    /// <summary>A call that takes longer makes the endpoint rest, so it has a quarter of the time of one place at most.</summary>
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(2);

    // While a new version of the application is rolled out, one node sends an event the other does not know yet.
    private static readonly TimeSpan UnknownFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan UnknownDelay = TimeSpan.FromMinutes(5);

    public static QueueHandlerDescriptor Consumer(WebhooksOptions options) {
        return new QueueHandlerDescriptor {
            Name = Name,
            // The delivery says how it ended.
            KeepDead = false, MaxAttempts = MaxAttempts, RetryDelay = DelayAfter, ExclusiveKeys = true, OwnPlaces = options.MaxConcurrentDeliveries,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(new WebhookCall(messages[0].Id)),
            DispatchAsync = static (services, call, ct) => SendAsync(services, (WebhookCall)call, ct),
            WaitsAgainAsync = static async (services, wait, ct) => {
                if (wait.Request is WebhookCall { Answer: not null } call)
                    await services.GetRequiredService<WebhookRecords>().FailedAsync(call, wait.Attempts, false, ct).ConfigureAwait(false);
            },
            EndedAsync = EndedAsync
        };
    }

    public static StoredMessage MessageOf(Guid deliveryId, Guid endpointId, DateTimeOffset dueAt) {
        return new StoredMessage { Id = deliveryId, Name = Name, Body = "", DueAt = dueAt, Key = endpointId.ToString("D") };
    }

    /// <summary>How long after an attempt the next one is due, with up to a tenth more, so that many of one hour do not come back at once.</summary>
    internal static TimeSpan DelayAfter(int attempt) {
        return Delays[Math.Min(attempt, Delays.Length) - 1] * (1 + Random.Shared.NextDouble() / 10);
    }

    private static async ValueTask<AppError?> SendAsync(IServiceProvider services, WebhookCall call, CancellationToken ct) {
        var records = services.GetRequiredService<WebhookRecords>();
        if (await records.FindDueAsync(call.DeliveryId, ct).ConfigureAwait(false) is not { } due) {
            call.IsOrphan = true;
            return null;
        }

        if (due.State != WebhookDeliveryState.Waiting) return null;

        var now = records.Now;
        if (!due.IsWanted) return Skips(call);
        if (services.GetRequiredService<WebhookCatalog>().Find(due.EventType) is null)
            return now - due.PublishedAt < UnknownFor
                ? AppError.RetryAfter(UnknownDelay, $"This node has no webhook event '{due.EventType}'.")
                : Skips(call);

        var secrets = WebhookSecrets.Open(services.GetRequiredService<IColumnProtector>(), due.EndpointId, due.Secret, due.PreviousSecret,
            due.PreviousUntil, now);
        var body = Encoding.UTF8.GetBytes(due.Body);
        var answer = await services.GetRequiredService<GuardedHttpClient>()
            .PostAsync(new Uri(due.Url), body, WebhookSecrets.Headers(due.EventId, now, body, secrets), ct).ConfigureAwait(false);
        call.Answered(due.EndpointId, now, answer, RestAfter(answer, due.Failures));
        if (call.IsDelivered) return null;

        var said = answer.Status is { } status ? $"The server of the endpoint answered {status}." : $"The server of the endpoint gave no answer ({answer.Problem}).";
        services.GetRequiredService<ILogger<WebhookCall>>()
            .LogInformation("The webhook endpoint {EndpointId} did not take the delivery {DeliveryId}: {Reason} {Detail}", due.EndpointId, call.DeliveryId, said,
                answer.Detail);
        return call.IsGone ? AppError.BusinessRule(said, "webhooks.gone")
            : answer.Status == 429 ? AppError.RetryAfter(call.Rest, said)
            : AppError.Internal(said, "webhooks.not_taken");
    }

    // The larger of what each reason asks for (FR-016). Only a server that is away rests longer each time: one that refuses an event is there.
    private static TimeSpan RestAfter(GuardedAnswer answer, int failures) {
        var rest = answer.Took > Slow ? answer.Took * 3 : TimeSpan.Zero;
        if (!WebhookCall.IsAwayAfter(answer)) return rest;

        var longer = FirstRest * Math.Pow(2, Math.Min(failures, 10));
        rest = Max(rest, longer < LongestRest ? longer : LongestRest);
        return answer.RetryAfter is { } asked ? Max(rest, asked < LongestAsked ? asked : LongestAsked) : rest;
    }

    private static TimeSpan Max(TimeSpan one, TimeSpan other) {
        return one > other ? one : other;
    }

    private static AppError? Skips(WebhookCall call) {
        call.IsSkipped = true;
        return null;
    }

    /// <summary>Writes the end of a delivery in the transaction that ends its message, also when no run saw it.</summary>
    private static async ValueTask EndedAsync(IServiceProvider services, MessageEnd end, CancellationToken ct) {
        var records = services.GetRequiredService<WebhookRecords>();
        switch (end.Request as WebhookCall) {
            case { IsOrphan: true }:
                await records.DropAsync(end.Id, ct).ConfigureAwait(false);
                break;
            case { IsSkipped: true }:
                await records.EndAsync(end.Id, WebhookDeliveryState.Skipped, null, ct).ConfigureAwait(false);
                break;
            case { IsDelivered: true } call:
                await records.SucceededAsync(call, end.Attempts, ct).ConfigureAwait(false);
                break;
            case { Answer: not null } call:
                await records.FailedAsync(call, end.Attempts, true, ct).ConfigureAwait(false);
                break;
            // Somebody took the message out of the queue, or its worker died at the last attempt.
            default:
                if (end.Outcome == MessageOutcome.Cancelled) await records.EndAsync(end.Id, WebhookDeliveryState.Skipped, null, ct).ConfigureAwait(false);
                else if (end.Outcome != MessageOutcome.Done) await records.EndAsync(end.Id, WebhookDeliveryState.Failed, end.Attempts, ct).ConfigureAwait(false);
                break;
        }
    }
}

/// <summary>One run of <c>webhooks.deliver</c>, and what it learned.</summary>
internal sealed class WebhookCall(Guid deliveryId) {
    public Guid DeliveryId { get; } = deliveryId;

    public Guid EndpointId { get; private set; }

    /// <summary>When the call began.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>What became of the call; <see langword="null"/> while there was none.</summary>
    public GuardedAnswer? Answer { get; private set; }

    /// <summary>How long the endpoint rests after it.</summary>
    public TimeSpan Rest { get; private set; }

    /// <summary>The endpoint was deleted.</summary>
    public bool IsOrphan { get; set; }

    /// <summary>The endpoint does not want it any more.</summary>
    public bool IsSkipped { get; set; }

    public bool IsDelivered => Answer?.Status is >= 200 and < 300;

    public bool IsGone => Answer?.Status == 410;

    public bool IsAway => Answer is { } answer && IsAwayAfter(answer);

    public void Answered(Guid endpointId, DateTimeOffset at, GuardedAnswer answer, TimeSpan rest) {
        EndpointId = endpointId;
        At = at;
        Answer = answer;
        Rest = rest;
    }

    /// <summary>No answer, an error of the server or a <c>429</c>: the next event would find the same.</summary>
    public static bool IsAwayAfter(GuardedAnswer answer) {
        return answer.Status is null or >= 500 or 429;
    }
}
