using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs;

/// <summary>
/// The jobs of the composed modules that are switched on (ADR-0221): their <see cref="JobDescriptor"/>s by command type,
/// for an enqueue, and by name and former name, for a worker that runs a stored job.
/// </summary>
/// <remarks>
/// A singleton built from the registered descriptors. The host refuses to start when two of them share a name or a former
/// name, so a composed host never sees a conflict here; a container built by hand that has one fails when the catalog is
/// created, with the same sentence.
/// </remarks>
public sealed class JobCatalog {
    private readonly Dictionary<Type, JobDescriptor> _byCommand = [];
    private readonly Dictionary<string, JobDescriptor> _byName = new(StringComparer.Ordinal);

    /// <summary>Indexes <paramref name="descriptors"/>.</summary>
    /// <exception cref="InvalidOperationException">Two jobs share a name or a former name, or two handlers a command.</exception>
    public JobCatalog(IEnumerable<JobDescriptor> descriptors) {
        ArgumentNullException.ThrowIfNull(descriptors);
        var all = descriptors.Distinct().ToList();
        if (Conflicts(all) is [var first, ..])
            throw new InvalidOperationException(first);

        foreach (var descriptor in all) {
            // The delivery of an event is no command a caller enqueues, and every consumer's has the same.
            if (descriptor.EventType is null) _byCommand[descriptor.CommandType] = descriptor;
            _byName[descriptor.Name] = descriptor;
            foreach (var alias in descriptor.Aliases)
                _byName[alias] = descriptor;
        }

        All = all;
    }

    /// <summary>Every composed job, in registration order.</summary>
    public IReadOnlyList<JobDescriptor> All { get; }

    /// <summary>
    /// The job that runs <paramref name="commandType"/>. For an enqueue that the build could not judge (<c>ELJOB004</c>
    /// judges the others): a command of a type parameter or of another assembly.
    /// </summary>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes the command; the message names it.</exception>
    public JobDescriptor For(Type commandType) {
        ArgumentNullException.ThrowIfNull(commandType);
        return _byCommand.TryGetValue(commandType, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException(
                $"The command '{commandType.FullName}' cannot be enqueued: no composed handler with [Job] takes it. Add "
                + "[Job(\"name\")] to its handler, and compose the handler's module and switch it on.");
    }

    /// <summary>The job whose handler takes <paramref name="commandType"/>, if a composed handler with <c>[Job]</c> does.</summary>
    internal bool TryFor(Type commandType, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JobDescriptor? descriptor) {
        ArgumentNullException.ThrowIfNull(commandType);
        return _byCommand.TryGetValue(commandType, out descriptor);
    }

    /// <summary>The job that runs <typeparamref name="TCommand"/>; see <see cref="For(Type)"/>.</summary>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes the command; the message names it.</exception>
    public JobDescriptor For<TCommand>() where TCommand : class {
        return For(typeof(TCommand));
    }

    /// <summary>
    /// The job a stored job of <paramref name="name"/> runs with: its current name or a former one. <see langword="false"/>
    /// for a name this application does not know, whose jobs a worker leaves alone.
    /// </summary>
    public bool TryGetByName(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JobDescriptor? descriptor) {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out descriptor);
    }

    /// <summary>
    /// One sentence per name or former name that two jobs share, and per command two jobs run: what the start check
    /// refuses (spec 0068, FR-003).
    /// </summary>
    internal static List<string> Conflicts(IReadOnlyList<JobDescriptor> descriptors) {
        var conflicts = new List<string>();
        var names = new Dictionary<string, JobDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
            foreach (var name in descriptor.Aliases.Prepend(descriptor.Name).Distinct(StringComparer.Ordinal)) {
                if (!names.TryGetValue(name, out var other)) {
                    names[name] = descriptor;
                    continue;
                }

                if (ReferenceEquals(other, descriptor))
                    continue;

                conflicts.Add(
                    $"Job {Describe(descriptor)} and job {Describe(other)} share the job name '{name}': a stored job of it "
                    + "would run with either. Rename one, and list a former name in the Aliases of one job only.");
            }

        foreach (var group in descriptors.Where(static d => d.EventType is null).GroupBy(static d => d.CommandType)
                     .Where(static g => g.Count() > 1)) {
            var jobs = group.ToList();
            conflicts.Add(
                $"Job {Describe(jobs[1])} and job {Describe(jobs[0])} run the same command '{group.Key.FullName}': an "
                + "enqueue would not know which one. Give each job a command of its own.");
        }

        return conflicts;
    }

    private static string Describe(JobDescriptor descriptor) {
        return $"'{descriptor.Name}' ({descriptor.HandlerType.Name} of module {descriptor.Module})";
    }
}
