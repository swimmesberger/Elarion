using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Schema;

/// <summary>
/// Describes what the application stores and a later build has to read: every contract the registered
/// <see cref="IStoredContracts"/> name, with the JSON Schema of its payload (ADR-0315). The build writes it as
/// <c>stored-schema.json</c> beside the operation schema and compares it with the released one. No client is generated from it.
/// </summary>
public static partial class StoredContractSchemaExporter {
    // The order of the document; the kinds of an application's own stores come after, by name.
    private static readonly string[] Kinds = [
        StoredContractKinds.Jobs, StoredContractKinds.Messages, StoredContractKinds.Entries, StoredContractKinds.Workflows,
        StoredContractKinds.Signals, StoredContractKinds.Objects, StoredContractKinds.Settings, StoredContractKinds.Consumers,
        StoredContractKinds.IdempotencyKeys, StoredContractKinds.ClientCommands
    ];

    // The name of a nested class has a '+', which a person who reads the diff should see as one.
    private static readonly JsonSerializerOptions Readable = new() {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Writes the description of everything the composed host stores.</summary>
    /// <param name="services">The host's services, built and not started: no database is read.</param>
    /// <param name="modulesByAssembly">
    /// The module of each assembly that holds only one, for a contract whose store does not name its module. A change of a module
    /// that comes in a package is reported for the module.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Two stores name the same contract, a kind is no word, or a payload cannot be described with the application's JSON options.
    /// </exception>
    [RequiresUnreferencedCode(OperationSchemaExporter.SchemaReflectionMessage)]
    [RequiresDynamicCode(OperationSchemaExporter.SchemaReflectionMessage)]
    public static string Generate(IServiceProvider services, IReadOnlyDictionary<string, string>? modulesByAssembly = null) {
        ArgumentNullException.ThrowIfNull(services);
        var options = OperationSchemaExporter.CreateSchemaOptions(services.GetService<IElarionJsonSerialization>()?.Options);
        // Without a validator no handler refuses a payload for a rule of its type.
        var validates = services.GetService<IServiceProviderIsService>()?.IsService(typeof(IRequestValidator)) == true;
        var kinds = new SortedDictionary<string, SortedDictionary<string, JsonObject>>(Comparer<string>.Create(CompareKinds));
        foreach (var contract in services.GetServices<IStoredContracts>().SelectMany(static store => store.Contracts)) {
            if (!KindPattern().IsMatch(contract.Kind) || contract.Kind == "title")
                throw new InvalidOperationException(
                    $"The stored contract '{contract.Name}' has the kind '{contract.Kind}'. A kind is letters and digits, the first a small "
                    + "letter, such as 'drafts'.");
            if (!kinds.TryGetValue(contract.Kind, out var contracts))
                kinds[contract.Kind] = contracts = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
            if (!contracts.TryAdd(contract.Name, Describe(contract, options, validates, modulesByAssembly)))
                throw new InvalidOperationException(
                    $"The stored contract '{contract.Name}' of the kind '{contract.Kind}' is declared twice. A name has one payload.");
        }

        var document = new JsonObject {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = "Elarion stored contracts"
        };
        foreach (var (kind, contracts) in kinds)
            document[kind] = new JsonObject(contracts.Select(static entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value)));

        return Write(document);
    }

    /// <summary>The document as the build writes it.</summary>
    internal static string Write(JsonObject document) {
        return document.ToJsonString(Readable);
    }

    [RequiresUnreferencedCode(OperationSchemaExporter.SchemaReflectionMessage)]
    [RequiresDynamicCode(OperationSchemaExporter.SchemaReflectionMessage)]
    private static JsonObject Describe(
        StoredContract contract, JsonSerializerOptions options, bool validates, IReadOnlyDictionary<string, string>? modulesByAssembly) {
        var entry = new JsonObject();
        if (contract.Aliases.Count > 0) entry["aliases"] = new JsonArray([.. contract.Aliases.Select(static alias => (JsonNode)alias)]);
        if ((contract.Module ?? ModuleOf(contract.PayloadType)) is { } module) entry["module"] = module;
        if (contract.IsHandled && validates) entry["validated"] = true;
        // What a client is told is written here and read there; everything else is read by a build of this application.
        var written = contract.Kind == StoredContractKinds.ClientCommands;
        if (contract.PayloadType is { } payload) entry["payload"] = SchemaOf(payload, written ? SchemaDirection.Response : SchemaDirection.Request);
        if (contract.ResultType is { } result) entry["result"] = SchemaOf(result, SchemaDirection.Request);
        return entry;

        string? ModuleOf(Type? type) {
            return type?.Assembly.GetName().Name is { } assembly ? modulesByAssembly?.GetValueOrDefault(assembly) : null;
        }

        JsonNode SchemaOf(Type type, SchemaDirection direction) {
            try {
                return OperationSchemaExporter.BuildPayloadSchema(type, options, direction);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) {
                throw new InvalidOperationException(
                    $"The stored contract '{contract.Name}' of the kind '{contract.Kind}' has the payload '{type}', which cannot be described: "
                    + ex.Message, ex);
            }
        }
    }

    private static int CompareKinds(string? one, string? other) {
        var (first, second) = (Array.IndexOf(Kinds, one), Array.IndexOf(Kinds, other));
        return (first, second) switch {
            (>= 0, >= 0) => first.CompareTo(second),
            (>= 0, _) => -1,
            (_, >= 0) => 1,
            _ => string.CompareOrdinal(one, other)
        };
    }

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$")]
    private static partial Regex KindPattern();
}
