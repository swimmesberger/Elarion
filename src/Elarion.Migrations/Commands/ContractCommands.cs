using System.Data.Common;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The contract commands on the application's command line (ADR-0163, ADR-0315): <c>contracts check</c> asks the database what it
/// holds that this build cannot read, so a deployment learns it before the new nodes start (spec 0161, FR-026 to FR-029).
/// <see cref="MigrationServiceCollectionExtensions.AddElarionMigrations"/> registers the one instance.
/// </summary>
/// <remarks>
/// It builds a service provider of its own from a copy of the application's registrations and resolves no hosted service: no
/// worker starts, no handler runs, and every statement reads. With <c>--json</c> standard output has the document and nothing
/// else; a refusal goes to standard error.
/// </remarks>
internal sealed class ContractCommands : IElarionCommand {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = CommandException.UsageError;

    private const string Usage =
        """
        Elarion contract commands (dotnet run -- contracts <command>):
          contracts check [--json]       asks the database what this build cannot read of it: jobs, messages, events and
                                         journal entries that wait, open workflow runs, the states of durable objects and
                                         settings; what has a name this build does not know; and which former names nothing
                                         is stored under. It changes nothing and prints no content. Exit 1 when something
                                         cannot be read, has an unknown name or could not be asked; --json writes the same
                                         as one JSON document

        On a store per tenant, contracts check takes one of
          --tenant <id>    the store of one tenant
          --all-tenants    the store of every active tenant
        and without one asks the application's own store and every active tenant's.
        """;

    public static readonly ContractCommands Instance = new();

    private ContractCommands() {
    }

    public IReadOnlyList<string> Groups { get; } = ["contracts"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var line = CommandLine.Parse(context.Arguments);
        // Read first, so a refusal of a JSON run goes to standard error.
        var json = line.Verb == "check" && line.Flag("json");
        var diagnostics = json ? context.Error : context.Output;
        try {
            return line.Verb switch {
                "check" => await CheckAsync(context, line, json, cancellationToken).ConfigureAwait(false),
                "help" or "--help" or "-h" => await HelpAsync(context.Output, Success).ConfigureAwait(false),
                _ => await HelpAsync(context.Output, UsageError, $"Unknown command '{string.Join(' ', context.Arguments)}'.")
                    .ConfigureAwait(false)
            };
        }
        catch (CommandException ex) {
            await diagnostics.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (Exception ex) when (CannotGoOn(ex)) {
            await diagnostics.WriteLineAsync($"contracts check failed: {ex.Message}").ConfigureAwait(false);
            return Failure;
        }
    }

    private static async Task<int> HelpAsync(TextWriter output, int exitCode, string? message = null) {
        if (message is not null) await output.WriteLineAsync(message).ConfigureAwait(false);
        await output.WriteLineAsync(Usage).ConfigureAwait(false);
        return exitCode;
    }

    private static async Task<int> CheckAsync(ElarionCommandContext context, CommandLine line, bool json, CancellationToken ct) {
        var tenantId = line.Option("tenant");
        var allTenants = line.Flag("all-tenants");
        line.ExpectNoOther();
        if (tenantId is not null && allTenants)
            throw new CommandException("contracts check takes one of --tenant and --all-tenants.", UsageError);

        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in context.Services) copy.Add(descriptor);
        await using var provider = copy.BuildServiceProvider();
        var tenants = provider.GetService<ITenantStoreMigrator>();
        if ((tenantId is not null || allTenants) && tenants is null)
            throw new CommandException(
                $"contracts check {(tenantId is null ? "--all-tenants" : $"--tenant {tenantId}")} acts on a store per tenant; this host "
                + "keeps one database.", UsageError);

        var reader = new ContractCheckReader();
        var stores = new List<ContractCheckStore>();
        var everyStore = tenantId is null && !allTenants;
        // The instance of a single tenant keeps one database, which is the tenant's.
        if (tenants is null || (everyStore && provider.GetService<IStoreLoop>() is not null))
            stores.Add(await reader.ReadAsync(provider, tenants is null ? ContractCheckStoreKind.Database : ContractCheckStoreKind.Application,
                null, provider.GetService<IMigrationRunner>(), ct).ConfigureAwait(false));
        if (tenants is not null)
            foreach (var id in tenantId is { } one ? [one] : await tenants.ListTenantsAsync(ct).ConfigureAwait(false))
                try {
                    await using var store = await tenants.OpenAsync(id, ct).ConfigureAwait(false);
                    stores.Add(await reader.ReadAsync(store.Services, ContractCheckStoreKind.Tenant, id, store.Runner, ct).ConfigureAwait(false));
                }
                catch (Exception ex) when (CannotGoOn(ex)) {
                    throw new CommandException($"contracts check failed on tenant '{id}': {ex.Message}", Failure);
                }

        // Nothing migrates the store of a tenant that is not active, so it cannot be asked; its rows are there all the same.
        var notAsked = tenants is null || tenantId is not null ? [] : await tenants.ListInactiveTenantsAsync(ct).ConfigureAwait(false);
        var document = new ContractCheckDocument {
            Ok = stores.All(static store => store.Ok), Stores = stores, NotRead = reader.NotRead, TenantsNotAsked = notAsked,
            UnusedFormerNames = everyStore && notAsked.Count == 0 && stores.All(static store => store.Problem is null)
                ? reader.UnusedFormerNames()
                : null
        };
        if (json)
            await context.Output.WriteLineAsync(JsonSerializer.Serialize(document, ContractCheckJsonContext.Default.ContractCheckDocument))
                .ConfigureAwait(false);
        else
            await ContractCheckText.WriteAsync(context.Output, document).ConfigureAwait(false);

        return document.Ok ? Success : Failure;
    }

    private static bool CannotGoOn(Exception exception) {
        return exception is InvalidOperationException or DbException or IOException or MigrationException;
    }
}
