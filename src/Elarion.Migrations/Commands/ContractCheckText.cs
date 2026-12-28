using System.Globalization;
using Elarion.Abstractions.Contracts;

namespace Elarion.Migrations;

/// <summary>The text of <c>contracts check</c>, without colours, so it reads in the log of a pipeline.</summary>
internal static class ContractCheckText {
    private const int MaxExamples = 5;

    public static async Task WriteAsync(TextWriter output, ContractCheckDocument document) {
        foreach (var store in document.Stores) {
            if (Heading(store) is { } heading) await output.WriteLineAsync(heading).ConfigureAwait(false);
            await WriteStoreAsync(output, store).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
        }

        if (document.Stores.Count == 0) await output.WriteLineAsync("There is no store to check.").ConfigureAwait(false);
        if (document.NotRead.Count > 0)
            await output.WriteLineAsync($"Not looked at, because the store cannot be asked: {string.Join(", ", document.NotRead)}.")
                .ConfigureAwait(false);
        if (document.TenantsNotAsked is { Count: > 0 } inactive)
            await output.WriteLineAsync($"Not asked, because they are not active: {(inactive.Count == 1 ? "the tenant" : "the tenants")} "
                                        + $"{string.Join(", ", inactive.Take(MaxExamples).Select(static tenant => $"'{tenant}'"))}"
                                        + (inactive.Count > MaxExamples ? $" and {Number(inactive.Count - MaxExamples)} more" : "")
                                        + ". What is stored there may still have any former name.").ConfigureAwait(false);
        if (document.UnusedFormerNames is { Count: > 0 } unused) {
            await output.WriteLineAsync("Nothing is stored under these former names any more, so they may go:").ConfigureAwait(false);
            foreach (var former in unused)
                await output.WriteLineAsync($"  {Word(former.Kind)} '{former.Name}', now '{former.PresentName}'").ConfigureAwait(false);
        }
    }

    public static string? Heading(ContractCheckStore store) {
        return store.Kind switch {
            ContractCheckStoreKind.Tenant => $"Tenant '{store.TenantId}':",
            ContractCheckStoreKind.Application => "The application's own store:",
            _ => null
        };
    }

    private static async Task WriteStoreAsync(TextWriter output, ContractCheckStore store) {
        var unreadable = store.Contracts.Where(static contract => contract.Failures.Count > 0).ToArray();
        if (unreadable.Length > 0) {
            await output.WriteLineAsync("This build cannot read these:").ConfigureAwait(false);
            foreach (var contract in unreadable)
                foreach (var failure in contract.Failures) {
                    await output.WriteLineAsync($"  {Word(contract.Kind)} '{contract.Name}', {Rows(failure.Rows)}: {failure.Problem}")
                        .ConfigureAwait(false);
                    foreach (var example in failure.Examples.Take(MaxExamples))
                        await output.WriteLineAsync($"    {example}").ConfigureAwait(false);
                    if (failure.Rows > MaxExamples && failure.Examples.Count > MaxExamples)
                        await output.WriteLineAsync($"    and {Number(failure.Rows - MaxExamples)} more").ConfigureAwait(false);
                }

            await output.WriteLineAsync("Start a build that reads them, or let the type accept the old form again.").ConfigureAwait(false);
        }

        var unknown = store.Contracts.Where(static contract => !contract.Known && contract.Open > 0).ToArray();
        if (unknown.Length > 0) {
            await output.WriteLineAsync("This build does not know these names, and nothing of it would take their rows:").ConfigureAwait(false);
            foreach (var contract in unknown)
                await output.WriteLineAsync($"  {Word(contract.Kind)} '{contract.Name}', {Rows(contract.Open)}").ConfigureAwait(false);
            await output.WriteLineAsync("List a former name in the Aliases of its contract, switch the module of another on, or start the build that has it.").ConfigureAwait(false);
        }

        var history = store.Contracts.Where(static contract => !contract.Known && contract.Open == 0).ToArray();
        if (history.Length > 0) {
            await output.WriteLineAsync("This build does not know these names either; nothing of it waits for their rows, so they stop no deployment:")
                .ConfigureAwait(false);
            foreach (var contract in history)
                await output.WriteLineAsync($"  {Word(contract.Kind)} '{contract.Name}', {Rows(contract.Ended)}").ConfigureAwait(false);
        }

        if (store.Problem is not null) await output.WriteLineAsync(store.Problem).ConfigureAwait(false);
        if (store.Ok)
            await output.WriteLineAsync($"This build can read what is stored: {Rows(store.Contracts.Sum(static contract => contract.Open))}.")
                .ConfigureAwait(false);
    }

    // The kinds are the keys of stored-schema.json; a kind of the application stays as it named it.
    private static string Word(string kind) {
        return kind switch {
            StoredContractKinds.Jobs => "job",
            StoredContractKinds.Messages => "message",
            StoredContractKinds.Entries => "journal entry",
            StoredContractKinds.Workflows => "workflow",
            StoredContractKinds.Signals => "signal",
            StoredContractKinds.Objects => "durable object",
            StoredContractKinds.Settings => "setting",
            StoredContractKinds.Consumers => "consumer",
            StoredContractKinds.IdempotencyKeys => "idempotency key",
            StoredContractKinds.ClientCommands => "client command",
            _ => kind
        };
    }

    private static string Rows(long count) {
        return count == 1 ? "1 row" : $"{Number(count)} rows";
    }

    private static string Number(long count) {
        return count.ToString(CultureInfo.InvariantCulture);
    }
}
