using Elarion.Abstractions;
using TimeTracking.Contract;

namespace TimeTracking.Api;

/// <summary>
/// The host's implementation of TimeTracking's required port: the application's staff. A kernel service, since the
/// host belongs to no module; the composition entry registers it, and the host would refuse to start without it
/// (ADR-0153). A real application reads its directory from wherever it keeps its people.
/// </summary>
[Service(typeof(IWorkerDirectory))]
internal sealed class StaffDirectory : IWorkerDirectory {
    private static readonly Dictionary<string, Worker> Staff = new(StringComparer.Ordinal) {
        ["ada"] = new Worker("ada", "Ada Lovelace"),
        ["grace"] = new Worker("grace", "Grace Hopper"),
        ["linus"] = new Worker("linus", "Linus Torvalds")
    };

    public ValueTask<Worker?> FindAsync(string person, CancellationToken cancellationToken) {
        return ValueTask.FromResult(Staff.GetValueOrDefault(person));
    }
}
