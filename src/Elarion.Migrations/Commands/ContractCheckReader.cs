using System.Data.Common;
using System.Text.Json;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Serialization;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// Asks every <see cref="IStoredContracts"/> of the host what a database holds, and says which of it this build knows. It keeps
/// the counts and the first rows of each problem, never a row.
/// </summary>
internal sealed class ContractCheckReader {
    /// <summary>The rows a problem names.</summary>
    public const int MaxExamples = 100;

    private const int MaxSteps = 5;

    private readonly Dictionary<(string Kind, string Name), StoredContract> _contracts = [];
    private readonly HashSet<(string Kind, string Name)> _used = [];
    private readonly SortedSet<string> _notRead = new(StringComparer.Ordinal);

    public IReadOnlyList<string> NotRead => [.. _notRead];

    /// <summary>Reads one database, in a scope of its own.</summary>
    public async Task<ContractCheckStore> ReadAsync(IServiceProvider services, ContractCheckStoreKind kind, string? tenantId,
        IMigrationRunner? runner, CancellationToken ct) {
        await using var scope = services.CreateAsyncScope();
        var stores = scope.ServiceProvider.GetServices<IStoredContracts>().ToArray();
        // All of them first: a store may tell of a row whose contract another one has.
        foreach (var contract in stores.SelectMany(static store => store.Contracts))
            foreach (var name in contract.Aliases.Prepend(contract.Name))
                _contracts.TryAdd((contract.Kind, name), contract);

        var options = scope.ServiceProvider.GetService<IElarionJsonSerialization>()?.Options;
        var found = new SortedDictionary<(string Kind, string Name), Tally>();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        Exception? error = null;
        foreach (var store in stores) {
            if (store.CheckAsync(scope.ServiceProvider, ct) is not { } answers) {
                _notRead.UnionWith(KindsOf(store));
                continue;
            }

            try {
                await foreach (var rows in answers.ConfigureAwait(false)) Add(found, rows, options);
            }
            catch (Exception ex) when (StoreDatabase.IsMissingTableOrColumn(ex)) {
                missing.UnionWith(KindsOf(store));
                error = ex;
            }
        }

        _used.UnionWith(found.Keys);
        return new ContractCheckStore {
            Kind = kind, TenantId = tenantId,
            Problem = error is null ? null : await MissingTablesAsync(runner, missing, error, ct).ConfigureAwait(false),
            Contracts = [.. found.Select(entry => ToRows(entry.Key.Kind, entry.Key.Name, entry.Value))]
        };
    }

    /// <summary>The former names no database has, of the kinds that were read.</summary>
    public IReadOnlyList<ContractCheckFormerName> UnusedFormerNames() {
        return [
            .. _contracts
                // A signal has the former names of its workflow, and goes with it.
                .Where(entry => entry.Key.Name != entry.Value.Name && entry.Key.Kind != StoredContractKinds.Signals
                                && !_used.Contains(entry.Key) && !_notRead.Contains(entry.Key.Kind))
                .OrderBy(static entry => entry.Key)
                .Select(static entry => new ContractCheckFormerName {
                    Kind = entry.Key.Kind, Name = entry.Key.Name, PresentName = entry.Value.Name
                })
        ];
    }

    private void Add(SortedDictionary<(string Kind, string Name), Tally> found, StoredContractRows rows, JsonSerializerOptions? options) {
        if (!found.TryGetValue((rows.Kind, rows.Name), out var tally)) found.Add((rows.Kind, rows.Name), tally = new Tally());
        tally.Open += rows.Open;
        tally.Ended += rows.Ended;
        var problem = rows.Problem ?? (rows.Error is { } error
            ? UnreadablePayloadException.Of(error, _contracts.GetValueOrDefault((rows.Kind, rows.Name))?.PayloadType, options).Message
            : null);
        if (problem is null) return;

        if (!tally.Failures.TryGetValue(problem, out var failure)) tally.Failures.Add(problem, failure = new Failure());
        failure.Rows++;
        if (rows.Row is not null && failure.Examples.Count < MaxExamples) failure.Examples.Add(rows.Row);
    }

    private ContractCheckRows ToRows(string kind, string name, Tally tally) {
        var contract = _contracts.GetValueOrDefault((kind, name));
        return new ContractCheckRows {
            Kind = kind, Name = name,
            // A row without a count is one the framework sends to itself: its name is no contract, and known.
            Known = contract is not null || (tally.Open == 0 && tally.Ended == 0),
            PresentName = contract is not null && contract.Name != name ? contract.Name : null,
            Open = tally.Open, Ended = tally.Ended,
            Failures = [
                .. tally.Failures.OrderByDescending(static failure => failure.Value.Rows).ThenBy(static failure => failure.Key, StringComparer.Ordinal)
                    .Select(static failure => new ContractCheckFailure {
                        Problem = failure.Key, Rows = failure.Value.Rows, Examples = failure.Value.Examples
                    })
            ]
        };
    }

    private static IEnumerable<string> KindsOf(IStoredContracts store) {
        return store.Contracts.Select(static contract => contract.Kind).Distinct();
    }

    // The command changes nothing, so it does not bring a database up to the build; it says what is missing.
    private static async Task<string> MissingTablesAsync(IMigrationRunner? runner, IReadOnlyCollection<string> kinds, Exception error,
        CancellationToken ct) {
        IReadOnlyList<MigrationStepInfo> pending = [];
        if (runner is not null) {
            try {
                pending = await runner.GetPendingAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbException or MigrationException or InvalidOperationException) {
                // The history cannot say more than the error did.
            }
        }

        var steps = string.Join(", ", pending.Take(MaxSteps).Select(static step => $"{step.Stream} {step.Name}"));
        var why = pending.Count switch {
            0 => error.Message.TrimEnd('.'),
            > MaxSteps => $"{pending.Count} steps are pending: {steps} and {pending.Count - MaxSteps} more",
            1 => $"a step is pending: {steps}",
            _ => $"{pending.Count} steps are pending: {steps}"
        };
        // A store may have rows of an earlier build and no contract in this one.
        return (kinds.Count > 0 ? $"Not read: {string.Join(", ", kinds)}. Their" : "Not everything was read. Some")
               + $" tables are missing or behind this build ({why}). Run 'db migrate' first.";
    }

    private sealed class Tally {
        public long Open { get; set; }
        public long Ended { get; set; }
        public Dictionary<string, Failure> Failures { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Failure {
        public long Rows { get; set; }
        public List<string> Examples { get; } = [];
    }
}
