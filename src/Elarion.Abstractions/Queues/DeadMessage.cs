using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Queues;

/// <summary>
/// A message its queue gave up on (ADR-0275, point 13). A handler of it gets each message that dies, for an application that
/// has to do something about it, such as marking a row of its own as failed.
/// </summary>
/// <remarks>
/// <para>
/// It is a message itself, in the queue <c>&lt;name&gt;.dead</c>, written in the transaction in which the first one dies: it
/// is retried as any other, and it comes too when the process died in the last attempt. The first message stays in its queue
/// with its error until someone sends it again or takes it out (<see cref="IQueueStore"/>); when it dies again, the handler
/// gets it again.
/// </para>
/// <para>
/// A message that expired comes too, with the error <see cref="QueueErrors.Expired"/>. That one is gone from its queue, so it cannot
/// be sent again.
/// </para>
/// <para>The host that runs the queue has to compose the handler: it is the one that knows whether to write the message.</para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class ThumbnailFailed(ISqlSession db) : IHandler&lt;DeadMessage&lt;MakeThumbnail&gt;&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(DeadMessage&lt;MakeThumbnail&gt; dead, CancellationToken ct) {
///         await db.ExecuteAsync($"UPDATE images SET failed = {dead.Error.Message} WHERE id = {dead.Message.ImageId}", ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
/// <typeparam name="T">The message that is dead.</typeparam>
public sealed record DeadMessage<T> where T : class {
    /// <summary>The message.</summary>
    public required T Message { get; init; }

    /// <summary>Its id, with which <see cref="IQueueStore.RetryAsync"/> sends it again.</summary>
    public required Guid Id { get; init; }

    /// <summary>What its last attempt failed with.</summary>
    public required AppError Error { get; init; }

    /// <summary>How many attempts it had.</summary>
    public required int Attempts { get; init; }
}

/// <summary>How a <see cref="DeadMessage{T}"/> is stored: the queue writes it without knowing the type. Called by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DeadMessageBody {
    /// <summary>What a queue's name ends with where its dead messages are sent.</summary>
    public const string Suffix = ".dead";

    /// <summary>The body for the end of a message whose own body is <paramref name="body"/>.</summary>
    public static string Write(MessageEnd end, string body) {
        ArgumentNullException.ThrowIfNull(end);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            json.WriteString("id", end.Id);
            json.WriteStartObject("error");
            json.WriteString("kind", end.Error?.Kind.ToString());
            json.WriteString("code", end.Error?.Code);
            json.WriteString("message", end.Error?.Message);
            json.WriteEndObject();
            json.WriteNumber("attempts", end.Attempts);
            json.WritePropertyName("message");
            json.WriteRawValue(body);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Reads what <see cref="Write"/> wrote.</summary>
    public static DeadMessage<T> Read<T>(string stored, JsonTypeInfo<T> typeInfo) where T : class {
        using var json = JsonDocument.Parse(stored);
        var root = json.RootElement;
        var error = root.GetProperty("error");
        return new DeadMessage<T> {
            Id = root.GetProperty("id").GetGuid(),
            Error = AppError.Create(
                Enum.TryParse<ErrorKind>(error.GetProperty("kind").GetString(), out var kind) ? kind : ErrorKind.Internal,
                error.GetProperty("message").GetString() ?? "", error.GetProperty("code").GetString()),
            Attempts = root.GetProperty("attempts").GetInt32(),
            Message = root.GetProperty("message").Deserialize(typeInfo) ?? throw new JsonException("A stored dead message is null.")
        };
    }
}
