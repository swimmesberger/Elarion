using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Elarion.Commands;
using Elarion.Jobs;
using Elarion.Migrations;
using Elarion.Workflows.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Workflows;

/// <summary>
/// The workflow commands on the application's command line (ADR-0163, spec 0083): <c>workflows check</c>, which replays
/// every open run of the database against the build and lists the runs that would stall, so a deployment pipeline learns
/// it before it rolls out (FR-033, FR-034, SC-004). <c>AddElarionWorkflows</c> registers the one instance.
/// </summary>
/// <remarks>
/// <para>
/// The command builds a service provider of its own from a copy of the application's registrations, as <c>jobs status</c>
/// does, and resolves no hosted service: no worker starts, no step is sent, and every statement reads.
/// </para>
/// <para>
/// Exit codes: 0 when every open run fits the build and no run of a name the build does not know is open; 1 when the
/// command lists a run, when a run of an unknown name is open, when a store cannot be read, or when the command failed; 2
/// for a usage error. With <c>--json</c> standard output carries the document and nothing else; a usage error or a
/// failure goes to standard error.
/// </para>
/// </remarks>
internal sealed class WorkflowCommands : IElarionCommand {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = CommandException.UsageError;

    private const string Usage =
        """
        Elarion workflow commands (dotnet run -- workflows <command>):
          workflows check [--json]       replays every open run against this build, up to its last recorded step,
                                         sending no step and writing nothing; lists the runs that would stall (a step
                                         asked for where the record has another, or an answer that no longer reads) or
                                         fail, with workflow, key, run and step, and every stored workflow name this
                                         build does not know; exit 1 when it lists a run, a run of an unknown name is
                                         open, or a store cannot be read; --json writes the same as one JSON document

        On a store per tenant, where runs live in the tenants' stores, workflows check takes one of
          --tenant <id>    the store of one tenant
          --all-tenants    the store of every active tenant
        and without one covers every active tenant's store.
        """;

    public static readonly WorkflowCommands Instance = new();

    private WorkflowCommands() {
    }

    public IReadOnlyList<string> Groups { get; } = ["workflows"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var output = context.Output;
        var line = CommandLine.Parse(context.Arguments);
        // Read first, so a refusal of a JSON run goes to standard error, beside a standard output that stays empty.
        var json = line.Verb == "check" && line.Flag("json");
        var diagnostics = json ? context.Error : output;
        try {
            return line.Verb switch {
                "check" => await CheckAsync(context, line, json, cancellationToken).ConfigureAwait(false),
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
            await diagnostics.WriteLineAsync($"workflows check failed: {ex.Message}").ConfigureAwait(false);
            return Failure;
        }
    }

    private static async Task<int> HelpAsync(TextWriter output, int exitCode, string? message = null) {
        if (message is not null) await output.WriteLineAsync(message).ConfigureAwait(false);
        await output.WriteLineAsync(Usage).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task<int> CheckAsync(ElarionCommandContext context, CommandLine line, bool json,
        CancellationToken ct) {
        var tenantId = line.Option("tenant");
        var allTenants = line.Flag("all-tenants");
        line.ExpectNoOther();
        if (tenantId is not null && allTenants)
            throw new CommandException("workflows check takes one of --tenant and --all-tenants.", UsageError);

        // A copy, as the database commands build theirs: the application's own provider is not built, and no hosted
        // service of this one is resolved, so no worker starts.
        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in context.Services) copy.Add(descriptor);
        await using var provider = copy.BuildServiceProvider();

        var tenants = provider.GetService<ITenantStoreMigrator>();
        if ((tenantId is not null || allTenants) && tenants is null)
            throw new CommandException(
                $"workflows check {(tenantId is null ? "--all-tenants" : $"--tenant {tenantId}")} acts on a store per "
                + "tenant; this host keeps one database.", UsageError);

        var stores = new List<WorkflowCheckStore>();
        if (tenants is null) {
            stores.Add(await ReadAsync(provider, WorkflowCheckStoreKind.Database, null,
                provider.GetService<IMigrationRunner>(), ct).ConfigureAwait(false));
        }
        else {
            IReadOnlyList<string> ids = tenantId is { } one ? [one] : await tenants.ListTenantsAsync(ct).ConfigureAwait(false);
            foreach (var id in ids) {
                try {
                    await using var store = await tenants.OpenAsync(id, ct).ConfigureAwait(false);
                    stores.Add(await ReadAsync(store.Services, WorkflowCheckStoreKind.Tenant, id, store.Runner, ct)
                        .ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException
                                               or MigrationException) {
                    throw new CommandException($"workflows check failed on tenant '{id}': {ex.Message}", Failure);
                }
            }
        }

        var document = new WorkflowCheckDocument {
            RunsListed = stores.Sum(static store => store.Runs.Count),
            UnknownWorkflowsOpen = stores.Any(static store => store.UnknownOpen),
            StoresWithProblems = stores.Any(static store => store.Problem is not null),
            Stores = stores
        };
        if (json) {
            await context.Output.WriteLineAsync(
                    JsonSerializer.Serialize(document, WorkflowCheckJsonContext.Default.WorkflowCheckDocument))
                .ConfigureAwait(false);
            foreach (var store in stores.Where(static store => store.Problem is not null))
                await context.Error.WriteLineAsync($"{Heading(store) ?? "workflows check:"} {store.Problem}")
                    .ConfigureAwait(false);
        }
        else {
            await WorkflowCheckText.WriteAsync(context.Output, document, tenants is not null).ConfigureAwait(false);
        }

        return document.RunsListed > 0 || document.UnknownWorkflowsOpen || document.StoresWithProblems
            ? Failure
            : Success;
    }

    // One store in a scope of its own; a store whose workflow or job tables are missing or behind the build answers a
    // sentence that says so instead: the command changes nothing, so it does not migrate them.
    private static async Task<WorkflowCheckStore> ReadAsync(IServiceProvider services, WorkflowCheckStoreKind kind,
        string? tenantId, IMigrationRunner? runner, CancellationToken ct) {
        try {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
                return await WorkflowCheckReader.ReadAsync(scope.ServiceProvider, kind, tenantId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (JobStatements.IsMissingTableOrColumn(ex)) {
            return new WorkflowCheckStore {
                Kind = kind, TenantId = tenantId, Problem = await MissingTablesAsync(runner, ex, ct).ConfigureAwait(false)
            };
        }
    }

    private static async Task<string> MissingTablesAsync(IMigrationRunner? runner, Exception error, CancellationToken ct) {
        IReadOnlyList<MigrationStepInfo> pending = [];
        if (runner is not null) {
            try {
                pending = [
                    .. (await runner.GetPendingAsync(ct).ConfigureAwait(false))
                    .Where(static step => step.Stream == WorkflowsMigrations.Stream.Name || step.Stream == "Elarion.Jobs")
                ];
            }
            catch (Exception ex) when (ex is DbException or MigrationException or InvalidOperationException) {
                // The history cannot say more than the error did.
            }
        }

        return pending.Count > 0
            ? $"The workflow tables are missing or behind this build: {pending.Count} step(s) are pending "
              + $"({string.Join(", ", pending.Select(static step => $"{step.Stream} {step.Name}"))}). Run 'db migrate' first."
            : $"The workflow tables are missing or behind this build ({error.Message.TrimEnd('.')}). Run 'db migrate' first.";
    }

    internal static string? Heading(WorkflowCheckStore store) {
        return store.Kind == WorkflowCheckStoreKind.Tenant ? $"Tenant '{store.TenantId}':" : null;
    }
}

/// <summary>
/// The text of <c>workflows check</c>: a table of the runs that do not fit and one of the unknown names, in aligned
/// columns without colours, so it reads in a pipeline's log; under a store per tenant each store under a heading.
/// </summary>
internal static class WorkflowCheckText {
    private const string None = "-";

    public static async Task WriteAsync(TextWriter output, WorkflowCheckDocument document, bool headings) {
        var first = true;
        foreach (var store in document.Stores) {
            if (!first) await output.WriteLineAsync().ConfigureAwait(false);
            first = false;
            if (headings && WorkflowCommands.Heading(store) is { } heading) await output.WriteLineAsync(heading).ConfigureAwait(false);
            await WriteStoreAsync(output, store).ConfigureAwait(false);
        }

        if (document.Stores.Count == 0) await output.WriteLineAsync("No tenant store to check.").ConfigureAwait(false);
    }

    private static async Task WriteStoreAsync(TextWriter output, WorkflowCheckStore store) {
        if (store.Problem is not null) {
            await output.WriteLineAsync(store.Problem).ConfigureAwait(false);
            return;
        }

        if (store.Runs.Count > 0) {
            await TableAsync(output, ["workflow", "key", "run", "cause", "step", "recorded", "asked", "stalled since"], [4],
                store.Runs.Select(static run => new[] {
                    run.Workflow, run.Key, run.RunId.ToString(), Cause(run.Cause),
                    run.Position?.ToString(CultureInfo.InvariantCulture) ?? None, run.Recorded ?? None, run.Asked ?? None,
                    run.StalledAt?.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? None
                })).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            foreach (var run in store.Runs)
                await output.WriteLineAsync($"{run.Workflow} {run.Key} ({run.RunId}): {run.Reason}").ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
        }

        if (store.UnknownWorkflows.Count > 0) {
            await TableAsync(output, ["unknown workflow", "open", "ended"], [1, 2],
                store.UnknownWorkflows.Select(static name => new[] {
                    name.Name, name.Open.ToString(CultureInfo.InvariantCulture),
                    name.Ended.ToString(CultureInfo.InvariantCulture)
                })).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
        }

        var stall = store.Runs.Count(static run => run.Cause is WorkflowCheckCause.StepsDiffer or WorkflowCheckCause.AnswerUnreadable);
        var fail = store.Runs.Count - stall;
        if (stall > 0)
            await output.WriteLineAsync(
                    $"{Runs(stall)} of {store.OpenRuns} open would stall with this build: deploy a version whose steps fit "
                    + "their records, or keep the old steps and give the new flow a new workflow name.")
                .ConfigureAwait(false);
        if (fail > 0)
            await output.WriteLineAsync($"{Runs(fail)} of {store.OpenRuns} open would fail with this build.")
                .ConfigureAwait(false);
        if (store.Runs.Count == 0)
            await output.WriteLineAsync($"Every open run fits this build ({Runs(store.OpenRuns)} replayed).")
                .ConfigureAwait(false);

        var blocking = store.UnknownWorkflows.Where(static name => name.Open > 0).Select(static name => name.Name).ToList();
        if (blocking.Count > 0)
            await output.WriteLineAsync(
                    $"Runs of workflows this build does not know are open: {string.Join(", ", blocking)}. No worker of this "
                    + "build advances them. Deploy the version that declares them, switch their module on, or list a "
                    + "renamed workflow's former name in its Aliases.")
                .ConfigureAwait(false);
        else if (store.UnknownWorkflows.Count > 0)
            await output.WriteLineAsync(
                    "The workflow names this build does not know have only ended runs: their history, no reason to stop a "
                    + "rollout.")
                .ConfigureAwait(false);
    }

    private static string Cause(WorkflowCheckCause cause) {
        return cause switch {
            WorkflowCheckCause.StepsDiffer => "steps differ",
            WorkflowCheckCause.AnswerUnreadable => "answer unreadable",
            WorkflowCheckCause.InputUnreadable => "input unreadable",
            _ => "fails"
        };
    }

    private static string Runs(long count) {
        return count == 1 ? "1 run" : $"{count.ToString(CultureInfo.InvariantCulture)} runs";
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
