using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Journals;

/// <summary>
/// The private queue of each consumer (ADR-0268, point 17): an entry it failed for waits there with the later ones of its
/// key, and the queue tries it again, in order, and keeps the dead ones.
/// </summary>
internal sealed class JournalPrivateQueues(JournalCatalog catalog) : IQueueHandlerSource {
    /// <inheritdoc />
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [
        .. catalog.Consumers.Select(static consumer => new QueueHandlerDescriptor {
            Name = NameOf(consumer.Name),
            MaxAttempts = consumer.MaxAttempts,
            InOrder = true,
            OpenAsync = (services, messages, ct) => consumer.OpenAsync(services, [EntryBody.Read(messages[0])], ct),
            DispatchAsync = consumer.DispatchAsync
        })
    ];

    public static string NameOf(string consumer) {
        return JournalConsumerDescriptor.PrivateQueuePrefix + consumer;
    }

    /// <summary>The key of an entry in the queue; keys are told apart by their text in every queue.</summary>
    public static string? KeyOf(string consumer, EntryRow entry) {
        return entry.Key is null ? null : $"{NameOf(consumer)}:{JournalHash.InTenant(entry.TenantId, entry.Key)}";
    }

    /// <summary>
    /// Sends entries of one tenant, in which the scope is: those with an error failed, and the others stand behind one that
    /// did.
    /// </summary>
    public static async ValueTask SendAsync(IServiceProvider services, string consumer, IReadOnlyList<(EntryRow Entry, AppError? Error, int Attempts)> entries,
        CancellationToken ct) {
        var queue = services.GetRequiredService<IQueueStore>();
        for (var first = 0; first < entries.Count;) {
            var trace = entries[first].Entry.TraceParent;
            var end = first + 1;
            while (end < entries.Count && entries[end].Entry.TraceParent == trace) end++;
            // The queue stores the trace it is called under: the one that appended the entry.
            using var _ = trace is null ? null : new Activity(JournalTelemetry.ActivitySourceName).SetParentId(trace).Start();
            await queue.EnqueueManyAsync([
                    .. entries.Skip(first).Take(end - first).Select(entry => {
                        var key = KeyOf(consumer, entry.Entry);
                        return new StoredMessage {
                            Id = JournalHash.MessageId(consumer, entry.Entry.Id), Name = NameOf(consumer), Body = EntryBody.Write(entry.Entry),
                            Key = key, InOrder = key is not null, Failure = entry.Error, FailedAttempts = entry.Attempts
                        };
                    })
                ], ct)
                .ConfigureAwait(false);
            first = end;
        }
    }

    /// <summary>An entry as a message holds it.</summary>
    private static class EntryBody {
        public static string Write(EntryRow entry) {
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer)) {
                json.WriteStartObject();
                json.WriteString("id", entry.Id);
                json.WriteString("name", entry.Name);
                json.WriteString("key", entry.Key);
                json.WriteString("appendedAt", entry.AppendedOnUtc);
                json.WriteString("trace", entry.TraceParent);
                json.WriteString("body", entry.Body); // As text: a layer may write what it likes.
                json.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        public static StoredEntry Read(StoredMessage message) {
            using var json = JsonDocument.Parse(message.Body);
            var root = json.RootElement;
            return new StoredEntry {
                Id = root.GetProperty("id").GetGuid(), MessageId = message.Id, Name = root.GetProperty("name").GetString()!,
                Key = root.GetProperty("key").GetString(), AppendedAt = root.GetProperty("appendedAt").GetDateTimeOffset(),
                TraceParent = root.GetProperty("trace").GetString(), Body = root.GetProperty("body").GetString()!
            };
        }
    }
}
