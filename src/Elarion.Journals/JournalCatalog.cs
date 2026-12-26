using Elarion.Abstractions.Journals;

namespace Elarion.Journals;

/// <summary>The journals and the consumers of the composed host.</summary>
internal sealed class JournalCatalog {
    private readonly Dictionary<string, Known> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, Known> _byType = [];
    private readonly Dictionary<string, JournalConsumerDescriptor> _consumers = new(StringComparer.Ordinal);

    /// <summary>A journal with the types of its entries.</summary>
    public sealed class Known {
        private readonly Dictionary<Type, JournalEntryType> _byType = [];
        private readonly Dictionary<string, JournalEntryType> _byName = new(StringComparer.Ordinal);

        public Known(JournalDescriptor descriptor) {
            Descriptor = descriptor;
            foreach (var entry in descriptor.Entries) {
                _byType.Add(entry.Type, entry);
                foreach (var name in entry.Aliases.Prepend(entry.Name))
                    if (!_byName.TryAdd(name, entry))
                        throw new InvalidOperationException($"Two entry types of the journal '{descriptor.Name}' are stored under '{name}'.");
            }
        }

        public JournalDescriptor Descriptor { get; }

        public JournalEntryType TypeOf(object entry) {
            return _byType.GetValueOrDefault(entry.GetType()) ?? throw new ArgumentException(
                $"'{entry.GetType().FullName}' is no entry of the journal '{Descriptor.Name}'. Mark it with [JournalEntry(\"name\")] in the "
                + "assembly of the journal.", nameof(entry));
        }

        /// <summary>The type stored under <paramref name="name"/>, or <see langword="null"/>.</summary>
        public JournalEntryType? Named(string name) {
            return _byName.GetValueOrDefault(name);
        }
    }

    public JournalCatalog(IEnumerable<JournalDescriptor> journals, IEnumerable<JournalConsumerDescriptor> consumers,
        IEnumerable<IJournalConsumerSource> sources) {
        foreach (var journal in journals) {
            var known = new Known(journal);
            if (!_byName.TryAdd(journal.Name, known))
                throw new InvalidOperationException($"Two journals have the name '{journal.Name}'. Give one of them another name.");
            if (journal.JournalType is { } type) _byType.Add(type, known);
        }

        foreach (var consumer in consumers.Concat(sources.SelectMany(static source => source.Consumers))) {
            if (!_consumers.TryAdd(consumer.Name, consumer))
                throw new InvalidOperationException(
                    $"Two consumers of a journal have the name '{consumer.Name}', under which their position is stored. Give one of them another name.");
            if (!_byName.ContainsKey(consumer.Journal))
                throw new InvalidOperationException(
                    $"The consumer '{consumer.Name}' reads the journal '{consumer.Journal}', which no composed module declares. Compose the "
                    + "module of the type with [Journal], or register its JournalDescriptor.");
        }

        var former = new HashSet<string>(StringComparer.Ordinal);
        foreach (var consumer in _consumers.Values)
            foreach (var name in consumer.Aliases)
                if (_consumers.ContainsKey(name) || !former.Add(name))
                    throw new InvalidOperationException(
                        $"The consumer '{consumer.Name}' of a journal lists the former name '{name}', which another consumer has or lists too. A "
                        + "position goes to one consumer.");

        Consumers = [.. _consumers.Values.OrderBy(static consumer => consumer.Name, StringComparer.Ordinal)];
        ConsumerNames = [.. Consumers.Select(static consumer => consumer.Name)];
        Journals = [.. _byName.Values.OrderBy(static journal => journal.Descriptor.Name, StringComparer.Ordinal)];
    }

    /// <summary>Every journal, by name.</summary>
    public IReadOnlyList<Known> Journals { get; }

    /// <summary>Every consumer, by name.</summary>
    public IReadOnlyList<JournalConsumerDescriptor> Consumers { get; }

    public IReadOnlyList<string> ConsumerNames { get; }

    public JournalConsumerDescriptor? Consumer(string name) {
        return _consumers.GetValueOrDefault(name);
    }

    public Known Journal(string name) {
        return _byName.GetValueOrDefault(name) ?? throw new InvalidOperationException(
            $"No composed module declares the journal '{name}'. Register its JournalDescriptor.");
    }

    public Known For(Type journalType) {
        return _byType.GetValueOrDefault(journalType) ?? throw new InvalidOperationException(
            $"No composed module declares the journal '{journalType.FullName}'. Mark the type with [Journal(\"name\")], in a module this host "
            + "composes; an entry is appended with IJournal of its journal's type.");
    }
}
