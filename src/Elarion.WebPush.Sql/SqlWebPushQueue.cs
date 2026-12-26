using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.WebPush.Sql;

/// <summary>
/// The durable <see cref="IWebPushQueue"/> (spec 0123): one message of the queue <see cref="WebPushDeliveries.Name"/> for each
/// subscription, written on the scope's session, so it commits or rolls back with the caller's other writes.
/// </summary>
internal sealed class SqlWebPushQueue(ISqlSession session, IQueueStore queue, WebPushOptions options, TimeProvider time) : IWebPushQueue {
    // A notification for everybody is written in several statements, so none carries a body for each of many thousand devices.
    private const int PerStatement = 1000;

    /// <inheritdoc />
    public async ValueTask<int> EnqueueToUsersAsync(IReadOnlyCollection<string> userIds, WebPushMessage message,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(message);
        // Refused here, where the caller can still shorten it, and not in a worker.
        _ = message.ToPayload();
        if (userIds.Count == 0) return 0;

        var owners = userIds.Distinct(StringComparer.Ordinal).ToList();
        var devices = await session.QueryAsync<PushSubscriptionOwnerRow>(
            $"{PushSubscriptionOwnerRow.Select} WHERE user_id IN {owners}", cancellationToken).ConfigureAwait(false);
        var expiresAt = time.GetUtcNow() + (message.TimeToLive ?? options.DefaultTimeToLive);
        foreach (var some in devices.Chunk(PerStatement))
            await queue.EnqueueManyAsync([
                .. some.Select(device => new StoredMessage {
                    Id = Guid.CreateVersion7(), Name = WebPushDeliveries.Name,
                    Body = QueuedPush.Of(device, message, expiresAt).Write()
                })
            ], cancellationToken).ConfigureAwait(false);
        return devices.Count;
    }
}

/// <summary>
/// The consumer of the queue: sends a notification to its one device and says by its answer whether another attempt helps.
/// </summary>
internal sealed class WebPushDeliveries(WebPushOptions options) : IQueueHandlerSource {
    /// <summary>The name of the messages, and of the queue they wait in.</summary>
    public const string Name = "webpush.send";

    // A notification that was to be shown at once (a time to live of zero) still survives a restart of the node.
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [
        new() {
            Name = Name,
            // Beside the places of the other queues: a push service that does not answer holds a place for half a minute.
            OwnPlaces = options.MaxConcurrentSends,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(QueuedPush.Read(messages[0].Body)),
            DispatchAsync = static (services, push, ct) => SendAsync(services, (QueuedPush)push, ct)
        }
    ];

    private static async ValueTask<AppError?> SendAsync(IServiceProvider services, QueuedPush push, CancellationToken ct) {
        var log = services.GetRequiredService<ILogger<WebPushDeliveries>>();
        var left = push.ExpiresAt - services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (left < -Grace) {
            log.LogInformation("A Web Push notification for user {UserId} is not sent: its time to live has passed.", push.UserId);
            return null;
        }

        // Gone, or somebody else's by now: the notification is for the user, not for the device.
        if (await services.GetRequiredService<SqlPushSubscriptionStore>().FindAsync(push.SubscriptionId, push.UserId, ct).ConfigureAwait(false)
            is not { } subscription) return null;

        var delivery = await services.GetRequiredService<IWebPushSender>()
            .SendToSubscriptionAsync(subscription, push.ToMessage(left > TimeSpan.Zero ? left : TimeSpan.Zero), ct).ConfigureAwait(false);
        var reason = delivery.StatusCode is { } status
            ? $"The push service answered {status}: {delivery.Reason ?? "no reason given"}"
            : delivery.Reason ?? "The push service was not reached.";
        return delivery.Outcome switch {
            WebPushDeliveryOutcome.Refused => AppError.BusinessRule(reason, WebPushErrorCodes.Refused),
            WebPushDeliveryOutcome.Failed when delivery.RetryAfter is { } delay => AppError.RetryAfter(delay, reason),
            WebPushDeliveryOutcome.Failed => AppError.Internal(reason, WebPushErrorCodes.Failed),
            _ => null
        };
    }
}

/// <summary>
/// The body of a message. It names the subscription by its id: the endpoint is a capability, and an operator may read a
/// message.
/// </summary>
internal sealed record QueuedPush {
    public required Guid SubscriptionId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public string? Url { get; init; }
    public string? Tag { get; init; }
    public WebPushUrgency Urgency { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }

    public static QueuedPush Of(PushSubscriptionOwnerRow device, WebPushMessage message, DateTimeOffset expiresAt) {
        return new QueuedPush {
            SubscriptionId = device.Id, UserId = device.UserId, Title = message.Title, Body = message.Body, Url = message.Url,
            Tag = message.Tag, Urgency = message.Urgency, ExpiresAt = expiresAt
        };
    }

    public WebPushMessage ToMessage(TimeSpan timeToLive) {
        return new WebPushMessage { Title = Title, Body = Body, Url = Url, Tag = Tag, Urgency = Urgency, TimeToLive = timeToLive };
    }

    public string Write() {
        return JsonSerializer.Serialize(this, WebPushSqlJson.Default.QueuedPush);
    }

    public static QueuedPush Read(string body) {
        return JsonSerializer.Deserialize(body, WebPushSqlJson.Default.QueuedPush)
               ?? throw new JsonException("The body of a Web Push message is the JSON null.");
    }
}

/// <summary>The JSON metadata of the package's own stored values.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QueuedPush))]
internal sealed partial class WebPushSqlJson : JsonSerializerContext;
