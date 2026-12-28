using System.Text.Json.Nodes;
using Elarion.Abstractions.Contracts;

namespace Elarion.Schema.Contracts;

/// <summary>
/// The contracts of <c>stored-schema.json</c>, and how each is compared. A kind this list does not name is the one of an
/// application's own store, whose rows are read by the build that is there.
/// </summary>
internal static class StoredContractBlocks {
    private const string Rename = "Rename the stored rows in a migration when it was renamed.";

    private static readonly IReadOnlyList<ContractBlock> Known = [
        Stored(StoredContractKinds.Jobs, "Job", "the command"),
        Stored(StoredContractKinds.Messages, "Message", "the message"),
        Stored(StoredContractKinds.Entries, "Journal entry", "the entry"),
        Stored(StoredContractKinds.Workflows, "Workflow", "the input"),
        Stored(StoredContractKinds.Signals, "Signal", "the value") with {
            KeepName = static _ => "Keep the signal until no open run waits for it, and the former name of its workflow with Aliases."
        },
        Stored(StoredContractKinds.Objects, "Durable object", "the state", ContractTraits.CannotWait | ContractTraits.ObjectState) with {
            KeepName = static _ => Rename
        },
        Stored(StoredContractKinds.Settings, "Setting", "the value", ContractTraits.CannotWait) with { KeepName = static _ => Rename },
        Stored(StoredContractKinds.Consumers, "Consumer", "the consumer"),
        Stored(StoredContractKinds.IdempotencyKeys, "Idempotent command", "the command") with {
            KeepName = static name => $"Keep the name with [Idempotent(Operation = \"{name}\")] when the command was renamed or moved."
        },
        new() {
            Kind = "Client command", Path = [StoredContractKinds.ClientCommands], Position = ContractPosition.OutsiderAnswer,
            KeepName = static _ => "Keep it beside the new one until every client knows that.",
            NewVersion = "Add a second command with the new shape.",
            Compare = static (before, now, report) => {
                Compare(before, now, "payload", ContractPosition.OutsiderAnswer, "the command", report);
                Compare(before, now, "result", ContractPosition.OutsiderRequest, "the result", report);
                CompareRest(before, now, report);
            }
        }
    ];

    // Compared by the blocks, or no promise: which module declares a contract.
    private static readonly HashSet<string> Members = ["aliases", "module", "validated", "payload", "result"];

    /// <summary>The blocks of the documents: the known ones, and one for each kind of the application's own.</summary>
    public static IReadOnlyList<ContractBlock> Of(params ReadOnlySpan<JsonObject> documents) {
        var blocks = new List<ContractBlock>(Known);
        foreach (var document in documents)
            foreach (var (member, _) in document)
                if (!OperationContracts.IsNoPromise(member) && blocks.All(block => block.Path[0] != member))
                    blocks.Add(Stored(member, $"Stored contract of '{member}'", "the payload", ContractTraits.CannotWait) with {
                        KeepName = static _ => "Keep its former name when it was renamed, or rename the stored rows in a migration."
                    });

        return blocks;
    }

    private static ContractBlock Stored(string member, string kind, string place, ContractTraits traits = ContractTraits.None) {
        return new ContractBlock {
            Kind = kind, Path = [member], Position = ContractPosition.Stored,
            Compare = (before, now, report) => {
                var validated = SchemaShape.Is(now, "validated");
                // Nothing checked the rows of the last release, so for them every rule is a new one.
                var released = validated && !SchemaShape.Is(before, "validated")
                    ? new JsonObject { ["payload"] = SchemaComparer.WithoutRules(before["payload"]) }
                    : before;
                Compare(released, now, "payload", ContractPosition.Stored, place, report,
                    validated ? traits | ContractTraits.Validated : traits);
                CompareRest(before, now, report);
            }
        };
    }

    private static void Compare(
        JsonObject before, JsonObject now, string member, ContractPosition position, string place, ContractReport report,
        ContractTraits traits = ContractTraits.None) {
        // A payload where there was none has no old form, and one nobody reads any more is dropped with its row.
        SchemaComparer.Compare(before[member], now[member], position, place, report.Add, traits);
    }

    private static void CompareRest(JsonObject before, JsonObject now, ContractReport report) {
        foreach (var member in before.Select(static entry => entry.Key).Union(now.Select(static entry => entry.Key)))
            if (!Members.Contains(member) && !JsonNode.DeepEquals(before[member], now[member]))
                report.Add(ContractChangeKind.Other, ContractPosition.Stored, "the contract", member);
    }
}
