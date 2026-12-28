using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Journals;

/// <summary>
/// The private queue of each consumer (ADR-0275, point 17): an entry it failed for waits there with the later ones of its
/// key, and the queue tries it again, in order, and keeps the dead ones. An entry for a role that another node holds goes the
/// same way, and that node takes it from there.
/// </summary>
internal sealed class JournalPrivateQueues(JournalCatalog catalog) : IQueueHandlerSource {
    /// <inheritdoc />
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [
        .. catalog.Consumers.Select(static consumer => new QueueHandlerDescriptor {
            Name = NameOf(consumer.Name),
            Aliases = [.. consumer.Aliases.Select(NameOf)],
            Queues = NamesOf(consumer),
            MaxAttempts = consumer.MaxAttempts,
            InOrder = true,
            OpenAsync = (services, messages, ct) => consumer.OpenAsync(services, [EntryBody.Read(messages[0])], ct),
            DispatchAsync = consumer.DispatchAsync
        })
    ];

    /// <inheritdoc />
    public StoredMessageNames? MessageNames { get; } = new() {
        Kind = StoredContractKinds.Consumers, Prefix = JournalConsumerDescriptor.PrivateQueuePrefix
    };

    public static string NameOf(string consumer) {
        return JournalConsumerDescriptor.PrivateQueuePrefix + consumer;
    }

    /// <summary>The names of its queue, former ones too.</summary>
    public static string[] NamesOf(JournalConsumerDescriptor consumer) {
        return [NameOf(consumer.Name), .. consumer.Aliases.Select(NameOf)];
    }

    /// <summary>The key of an entry in the queue <paramref name="name"/>; keys are told apart by their text in every queue.</summary>
    public static string? KeyIn(string name, EntryRow entry) {
        return entry.Key is null ? null : $"{name}:{JournalHash.InTenant(entry.TenantId, entry.Key)}";
    }

    /// <summary>
    /// The key an entry has behind the ones that <paramref name="failed"/> names: a former one while entries wait under it, so
    /// it stands behind them.
    /// </summary>
    public static string? KeyOf(JournalConsumerDescriptor consumer, EntryRow entry, IReadOnlySet<string> failed) {
        foreach (var former in consumer.Aliases)
            if (KeyIn(NameOf(former), entry) is { } key && failed.Contains(key)) return key;

        return KeyIn(NameOf(consumer.Name), entry);
    }

    /// <summary>The role whose holder alone may handle an entry of the tenant in which the scope is.</summary>
    /// <remarks>
    /// <see langword="null"/> also when it cannot be told, mostly because the entry cannot be read: it then fails like any
    /// other, and does not hold up the slice.
    /// </remarks>
    public static string? RoleOf(IServiceProvider services, JournalConsumerDescriptor consumer, EntryRow entry) {
        if (consumer.RoleOf is not { } roleOf) return null;

        try {
            return roleOf(services, entry.ToStored(consumer.Name));
        }
        catch (Exception ex) {
            services.GetService<ILogger<JournalWorker>>()?.LogWarning(ex,
                "The role of the entry {Number} is unknown to the journal consumer '{Consumer}', so any node may handle it.", entry.Number, consumer.Name);
            return null;
        }
    }

    /// <summary>
    /// Sends entries of one tenant, in which the scope is: those with an error failed, and the others stand behind one that
    /// did, or are for a role that another node holds.
    /// </summary>
    public static async ValueTask SendAsync(IServiceProvider services, JournalConsumerDescriptor consumer, IReadOnlySet<string> failed,
        IReadOnlyList<(EntryRow Entry, AppError? Error, int Attempts)> entries, CancellationToken ct) {
        await services.GetRequiredService<IQueueStore>().EnqueueManyAsync([
                .. entries.Select(entry => {
                    var key = KeyOf(consumer, entry.Entry, failed);
                    return new StoredMessage {
                        Id = JournalHash.MessageId(consumer.Name, entry.Entry.Id), Name = NameOf(consumer.Name), Body = EntryBody.Write(entry.Entry),
                        Key = key, InOrder = key is not null, Failure = entry.Error, FailedAttempts = entry.Attempts,
                        Role = RoleOf(services, consumer, entry.Entry), TraceParent = entry.Entry.TraceParent
                    };
                })
            ], ct)
            .ConfigureAwait(false);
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
