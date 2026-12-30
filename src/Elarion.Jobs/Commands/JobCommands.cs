using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Elarion.Commands;
using Elarion.Jobs.Migrations;
using Elarion.Jobs.Migrations.Catalog;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// The job commands on the application's command line (ADR-0163, spec 0082): <c>jobs status</c>, which reports what waits
/// and what the build does not know, so a deployment checks the stored jobs before it rolls out.
/// <c>AddElarionJobs</c> registers the one instance.
/// </summary>
/// <remarks>
/// <para>
/// The command builds a service provider of its own from a copy of the application's registrations, as the database
/// commands do, and resolves no hosted service: the job worker does not start, no worker row is written, no lease taken,
/// and every statement reads (FR-021).
/// </para>
/// <para>
/// Exit codes, as the database commands give them: 0 when nothing the build does not know waits or runs; 1 when a job of
/// such a name waits or runs, when a store cannot be read (its job tables missing or behind the build), or when the
/// command failed; 2 for a usage error. With <c>--json</c> standard output carries the document and nothing else; a usage
/// error or a failure goes to standard error.
/// </para>
/// </remarks>
internal sealed class JobCommands : IElarionCommand {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = CommandException.UsageError;

    private const string Usage =
        """
        Elarion job commands (dotnet run -- jobs <command>):
          jobs status [--json]           per queue the waiting, running, failed and interrupted jobs, the oldest
                                         overdue job, the pause and until when a job holds the queue; the schedules
                                         with their next time and pause;
                                         every stored job name and schedule this build does not know, with its jobs
                                         by state; exit 1 when a job of such a name waits or runs, or a store cannot
                                         be read; --json writes the same as one JSON document

        On a host with several stores, jobs status takes one of
          --store <key>    one store (with Elarion.Tenancy, the id of its tenant)
          --all-stores     every active store
          --own-store      the application's own store
        and without one covers the application's own store and every active one.
        """;

    public static readonly JobCommands Instance = new();

    private JobCommands() {
    }

    public IReadOnlyList<string> Groups { get; } = ["jobs"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var output = context.Output;
        var line = CommandLine.Parse(context.Arguments);
        // Read first, so a refusal of a JSON run goes to standard error, beside a standard output that stays empty.
        var json = line.Verb == "status" && line.Flag("json");
        var diagnostics = json ? context.Error : output;
        try {
            return line.Verb switch {
                "status" => await StatusAsync(context, line, json, cancellationToken).ConfigureAwait(false),
                "help" or "--help" or "-h" => await HelpAsync(output, Success).ConfigureAwait(false),
                _ => await HelpAsync(output, UsageError, $"Unknown command '{string.Join(' ', context.Arguments)}'.")
                    .ConfigureAwait(false)
            };
        }
        catch (CommandException ex) {
            await diagnostics.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException or MigrationException) {
            await diagnostics.WriteLineAsync($"jobs status failed: {ex.Message}").ConfigureAwait(false);
            return Failure;
        }
    }

    private static async Task<int> HelpAsync(TextWriter output, int exitCode, string? message = null) {
        if (message is not null) await output.WriteLineAsync(message).ConfigureAwait(false);
        await output.WriteLineAsync(Usage).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task<int> StatusAsync(ElarionCommandContext context, CommandLine line, bool json,
        CancellationToken ct) {
        var target = StatusTarget.Read(line);
        line.ExpectNoOther();

        // A copy, as the database commands build theirs: the application's own provider is not built, and no hosted
        // service of this one is resolved, so the job worker never starts.
        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in context.Services) copy.Add(descriptor);
        await using var provider = copy.BuildServiceProvider();

        var others = provider.GetService<IStoreMigrator>();
        if (target.Any && others is null)
            throw new CommandException(
                $"jobs status {target} picks one of several stores; this host keeps one database.", UsageError);

        var stores = new List<JobStoreStatus>();
        if (others is null) {
            stores.Add(await ReadAsync(provider, JobStatusStore.Database, null, provider.GetService<IMigrationRunner>(),
                JobsMigrations.Stream.Name, ct).ConfigureAwait(false));
        }
        else {
            if (!target.Others)
                stores.Add(await ReadAsync(provider, JobStatusStore.Own, null, provider.GetService<IMigrationRunner>(),
                    JobsCatalogMigrations.Stream.Name, ct).ConfigureAwait(false));

            if (!target.Own) {
                IReadOnlyList<string> ids = target.Store is { } one ? [one] : await others.ListStoresAsync(ct).ConfigureAwait(false);
                foreach (var key in ids) {
                    try {
                        await using var store = await others.OpenAsync(key, ct).ConfigureAwait(false);
                        stores.Add(await ReadAsync(store.Services, JobStatusStore.Keyed, key, store.Runner,
                            JobsMigrations.Stream.Name, ct).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException
                                                   or MigrationException) {
                        throw new CommandException($"jobs status failed on store '{key}': {ex.Message}", Failure);
                    }
                }
            }
        }

        var document = new JobStatusDocument {
            UnknownJobsWaitOrRun = stores.Any(static store => store.UnknownWaitOrRun),
            StoresWithProblems = stores.Any(static store => store.Problem is not null),
            Stores = stores
        };
        if (json) {
            await context.Output.WriteLineAsync(JsonSerializer.Serialize(document, JobStatusJsonContext.Default.JobStatusDocument))
                .ConfigureAwait(false);
            foreach (var store in stores.Where(static store => store.Problem is not null))
                await context.Error.WriteLineAsync($"{Heading(store) ?? "jobs status:"} {store.Problem}").ConfigureAwait(false);
        }
        else {
            await JobStatusText.WriteAsync(context.Output, document, others is not null).ConfigureAwait(false);
        }

        return document.UnknownJobsWaitOrRun || document.StoresWithProblems ? Failure : Success;
    }

    /// <summary>
    /// Reads one store in a scope of <paramref name="services"/>; a store whose job tables are missing or behind the build
    /// answers a sentence that says so instead (FR-021: the command changes nothing, so it does not migrate them).
    /// </summary>
    private static async Task<JobStoreStatus> ReadAsync(IServiceProvider services, JobStatusStore kind, string? key,
        IMigrationRunner? runner, string stream, CancellationToken ct) {
        try {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
                return await JobStatusReader.ReadAsync(scope.ServiceProvider, kind, key, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoreDatabase.IsMissingTableOrColumn(ex)) {
            return new JobStoreStatus {
                Kind = kind, Store = key, Problem = await MissingTablesAsync(runner, stream, ex, ct).ConfigureAwait(false)
            };
        }
        catch (InvalidOperationException ex) when (kind == JobStatusStore.Own
                                                    && services.GetService<JobsOwnStoreTables>() is null) {
            // The application's own store has no job tables at all: the job store was added before the stores (spec 0070, FR-009).
            return new JobStoreStatus { Kind = kind, Problem = ex.Message };
        }
    }

    // The sentence for a store whose job tables are not where the build needs them, with the pending steps of the job
    // stream when the migration history names them.
    private static async Task<string> MissingTablesAsync(IMigrationRunner? runner, string stream, Exception error,
        CancellationToken ct) {
        IReadOnlyList<MigrationStepInfo> pending = [];
        if (runner is not null) {
            try {
                pending = [.. (await runner.GetPendingAsync(ct).ConfigureAwait(false)).Where(step => step.Stream == stream)];
            }
            catch (Exception ex) when (ex is DbException or MigrationException or InvalidOperationException) {
                // The history cannot say more than the error did.
            }
        }

        return pending.Count > 0
            ? $"The job tables are missing or behind this build: {pending.Count} step(s) of the stream '{stream}' are "
              + $"pending ({string.Join(", ", pending.Select(static step => step.Name))}). Run 'db migrate' first."
            : $"The job tables are missing or behind this build ({error.Message.TrimEnd('.')}). Run 'db migrate' first.";
    }

    internal static string? Heading(JobStoreStatus store) {
        return store.Kind switch {
            JobStatusStore.Own => "The application's own store:",
            JobStatusStore.Keyed => $"Store '{store.Store}':",
            _ => null
        };
    }

    /// <summary>
    /// Which of a host's stores the command covers, as the database commands pick them (ADR-0166):
    /// <c>--store &lt;key&gt;</c>, <c>--all-stores</c> or <c>--own-store</c>, one at a time; none is the application's own
    /// store and every active one.
    /// </summary>
    private sealed record StatusTarget(string? Store, bool AllStores, bool Own) {
        public bool Any => Store is not null || AllStores || Own;

        public bool Others => Store is not null || AllStores;

        public static StatusTarget Read(CommandLine line) {
            var target = new StatusTarget(line.Option("store"), line.Flag("all-stores"), line.Flag("own-store"));
            if ((target.Store is null ? 0 : 1) + (target.AllStores ? 1 : 0) + (target.Own ? 1 : 0) > 1)
                throw new CommandException("jobs status takes one of --store, --all-stores and --own-store.", UsageError);
            return target;
        }

        public override string ToString() {
            return Store is { } store ? $"--store {store}" : AllStores ? "--all-stores" : Own ? "--own-store" : "";
        }
    }
}

/// <summary>
/// The text of <c>jobs status</c>: a table per part of each store, in aligned columns without colours, so it reads in a
/// pipeline's log; with several stores each under a heading, as the database commands write them.
/// </summary>
internal static class JobStatusText {
    private const string None = "-";

    public static async Task WriteAsync(TextWriter output, JobStatusDocument document, bool headings) {
        var first = true;
        foreach (var store in document.Stores) {
            if (!first) await output.WriteLineAsync().ConfigureAwait(false);
            first = false;
            if (headings && JobCommands.Heading(store) is { } heading) await output.WriteLineAsync(heading).ConfigureAwait(false);
            await WriteStoreAsync(output, store).ConfigureAwait(false);
        }
    }

    private static async Task WriteStoreAsync(TextWriter output, JobStoreStatus store) {
        if (store.Problem is not null) {
            await output.WriteLineAsync(store.Problem).ConfigureAwait(false);
            return;
        }

        if (store.Queues.Count > 0)
            await TableAsync(output,
                ["queue", "waiting", "running", "failed", "interrupted", "oldest overdue", "paused", "held"],
                [1, 2, 3, 4],
                store.Queues.Select(static queue => new[] {
                    queue.Name, Count(queue.Waiting), Count(queue.Running), Count(queue.Failed), Count(queue.Interrupted),
                    Time(queue.OldestOverdueAt), Pause(queue.PausedAt, queue.PauseNote),
                    Hold(queue.HeldUntil, queue.HoldReason)
                })).ConfigureAwait(false);

        if (store.Queues.Sum(static queue => queue.Waiting + queue.Running) == 0
            && store.UnknownJobs.Sum(static name => name.Jobs.Waiting + name.Jobs.Running) == 0)
            await output.WriteLineAsync("Nothing waits or runs.").ConfigureAwait(false);

        if (store.Schedules.Count > 0) {
            await output.WriteLineAsync().ConfigureAwait(false);
            await TableAsync(output, ["schedule", "next", "paused"], [],
                store.Schedules.Select(static schedule => new[] {
                    schedule.Name, schedule.IsEnabled ? Time(schedule.NextAt) : "switched off",
                    Pause(schedule.PausedAt, schedule.PauseNote)
                })).ConfigureAwait(false);
        }

        if (store.UnknownJobs.Count > 0) {
            await output.WriteLineAsync().ConfigureAwait(false);
            await TableAsync(output,
                ["unknown job", "waiting", "running", "succeeded", "failed", "interrupted", "cancelled", "superseded"],
                [1, 2, 3, 4, 5, 6, 7],
                store.UnknownJobs.Select(static name => new[] {
                    name.Name, Count(name.Jobs.Waiting), Count(name.Jobs.Running), Count(name.Jobs.Succeeded),
                    Count(name.Jobs.Failed), Count(name.Jobs.Interrupted), Count(name.Jobs.Cancelled),
                    Count(name.Jobs.Superseded)
                })).ConfigureAwait(false);
        }

        if (store.UnknownSchedules.Count > 0) {
            await output.WriteLineAsync().ConfigureAwait(false);
            await TableAsync(output, ["unknown schedule", "renamed to", "paused"], [],
                store.UnknownSchedules.Select(static schedule => new[] {
                    schedule.Name, schedule.RenamedTo ?? None, Pause(schedule.PausedAt, schedule.PauseNote)
                })).ConfigureAwait(false);
        }

        await output.WriteLineAsync().ConfigureAwait(false);
        var blocking = store.UnknownJobs.Where(static name => name.Jobs.Waiting + name.Jobs.Running > 0)
            .Select(static name => name.Name).ToList();
        if (blocking.Count > 0)
            await output.WriteLineAsync(
                    $"Jobs of {Names(blocking.Count, "name")} this build does not know wait or run: {string.Join(", ", blocking)}. "
                    + "No worker of this build starts them. Deploy the version that declares them, switch their module on, "
                    + "or list a renamed job's former name in its Aliases.")
                .ConfigureAwait(false);

        var ended = store.UnknownJobs.Count - blocking.Count;
        if (ended > 0)
            await output.WriteLineAsync(
                    $"{Names(ended, "name")} this build does not know {(ended == 1 ? "has" : "have")} only ended jobs: "
                    + "their history, no reason to stop a rollout.")
                .ConfigureAwait(false);

        if (store.UnknownSchedules.Count > 0)
            await output.WriteLineAsync(
                    $"{Names(store.UnknownSchedules.Count, "stored schedule")} this build does not know "
                    + $"{(store.UnknownSchedules.Count == 1 ? "enqueues" : "enqueue")} nothing; no reason to stop a rollout.")
                .ConfigureAwait(false);

        if (store.UnknownJobs.Count == 0 && store.UnknownSchedules.Count == 0)
            await output.WriteLineAsync("Every stored job name and schedule is known to this build.").ConfigureAwait(false);
    }

    private static string Names(int count, string noun) {
        return count == 1 ? $"1 {noun}" : $"{count} {noun}s";
    }

    private static string Count(long value) {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    // Universal sortable, in UTC: 2026-06-01 14:00:00Z.
    private static string Time(DateTimeOffset? value) {
        return value?.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? None;
    }

    private static string Pause(DateTimeOffset? pausedAt, string? note) {
        if (pausedAt is null) return None;

        return note is null ? $"since {Time(pausedAt)}" : $"since {Time(pausedAt)} ({note})";
    }

    private static string Hold(DateTimeOffset? heldUntil, string? reason) {
        if (heldUntil is null) return None;

        return reason is null ? $"until {Time(heldUntil)}" : $"until {Time(heldUntil)} ({reason})";
    }

    // Columns two spaces apart, each as wide as its widest cell; the numbers right-aligned, the rest left-aligned.
    private static async Task TableAsync(TextWriter output, string[] header, int[] numeric, IEnumerable<string[]> rows) {
        var all = new List<string[]> { header };
        all.AddRange(rows);
        var widths = new int[header.Length];
        foreach (var row in all)
            for (var column = 0; column < row.Length; column++)
                widths[column] = Math.Max(widths[column], row[column].Length);

        var text = new StringBuilder();
        foreach (var row in all) {
            text.Clear();
            for (var column = 0; column < row.Length; column++) {
                if (column > 0) text.Append("  ");
                text.Append(numeric.Contains(column)
                    ? row[column].PadLeft(widths[column])
                    : row[column].PadRight(widths[column]));
            }

            await output.WriteLineAsync(text.ToString().TrimEnd()).ConfigureAwait(false);
        }
    }
}
