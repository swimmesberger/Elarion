using Elarion.Abstractions;
using TimeTracking.Contract;

namespace TimeTracking.Lite;

/// <summary>
/// This host's implementation of TimeTracking's required port: every application that composes TimeTracking implements
/// it once, and refuses to start without it (ADR-0153).
/// </summary>
[Service(typeof(IWorkerDirectory))]
internal sealed class StaffDirectory : IWorkerDirectory {
    private static readonly Dictionary<string, Worker> Staff = new(StringComparer.Ordinal) {
        ["ada"] = new Worker("ada", "Ada Lovelace"),
        ["grace"] = new Worker("grace", "Grace Hopper")
    };

    public ValueTask<Worker?> FindAsync(string person, CancellationToken cancellationToken) {
        return ValueTask.FromResult(Staff.GetValueOrDefault(person));
    }
}
