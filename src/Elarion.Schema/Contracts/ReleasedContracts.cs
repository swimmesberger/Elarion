using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>A document the build wrote, and the file below the contracts folder that holds the released one.</summary>
/// <param name="Name">The path below the contracts folder, with forward slashes: <c>rpc-schema.json</c>.</param>
/// <param name="Path">The file the build wrote.</param>
internal sealed record ContractFile(string Name, string Path);

/// <summary>Why <see cref="ReleasedContracts.Accept"/> or a comparison could not be done; the text is for the developer.</summary>
internal sealed class ContractsException(string message) : Exception(message);

/// <summary>What accepting did.</summary>
internal sealed record AcceptedContracts {
    /// <summary>The breaks that kept it from accepting without names; the files are as they were.</summary>
    public IReadOnlyList<ContractChange> Refused { get; init; } = [];

    /// <summary>The files below the contracts folder that are different now.</summary>
    public IReadOnlyList<string> Changed { get; init; } = [];
}

/// <summary>
/// The folder with the released contracts (spec 0161, FR-005): compares the documents of a build with it, and makes them the
/// released ones. It works on files alone and starts nothing (FR-009).
/// </summary>
internal sealed class ReleasedContracts(string folder, IReadOnlyList<ContractFile> current) {
    /// <summary>The operation schema's name in the folder.</summary>
    public const string OperationsFile = "rpc-schema.json";

    /// <summary>The name of the description of what is stored in the folder.</summary>
    public const string StoredFile = "stored-schema.json";

    /// <summary>The folder of the HTTP APIs' documents, one file per API.</summary>
    public const string HttpApiFolder = "openapi/";

    private const string All = "*";
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Whether the application keeps released contracts: the folder exists.</summary>
    public bool Exist => Directory.Exists(folder);

    /// <summary>The notes and breaks of every contract, in the order of the documents.</summary>
    public IReadOnlyList<ContractChange> Compare() {
        var changes = new List<ContractChange>();
        if (!Exist) return changes;

        foreach (var file in current)
            if (File.Exists(Released(file.Name)))
                changes.AddRange(Compare(file.Name, Read(Released(file.Name)), Read(file.Path)));
        foreach (var name in GoneApis())
            changes.Add(new ContractChange(Api(name), new ContractFinding {
                Kind = ContractChangeKind.ContractRemoved, Position = ContractPosition.OutsiderRequest
            }));

        return changes;
    }

    /// <summary>The packages the modules come in, by module; the released ones count for a module that is gone.</summary>
    public IReadOnlyDictionary<string, string> Packages() {
        var packages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in new[] { Released(OperationsFile), current.FirstOrDefault(static file => file.Name == OperationsFile)?.Path })
            if (path is not null && File.Exists(path))
                foreach (var (module, package) in Read(path)["packages"] as JsonObject ?? [])
                    packages[module] = SchemaShape.Text(package) ?? module;

        return packages;
    }

    /// <summary>
    /// Makes current contracts the released ones: without names all of them, unless one has a break; with names those, also
    /// the broken ones, and no other; with <c>*</c> all of them whatever they break.
    /// </summary>
    /// <param name="names">
    /// Names of contracts, with their kind before them where two have the same (<c>job:invoices.send</c>), or of packaged modules,
    /// or <c>*</c>.
    /// </param>
    /// <exception cref="ContractsException">A name no contract has, or two broken ones.</exception>
    public AcceptedContracts Accept(IReadOnlyCollection<string> names) {
        if (names.Count == 0) {
            var breaks = Compare().Where(static change => change.Level == ContractLevel.Break).ToList();
            return breaks.Count > 0 ? new AcceptedContracts { Refused = breaks } : AcceptAll();
        }

        if (names.Contains(All)) return AcceptAll();
        if (!Exist)
            throw new ContractsException(
                $"There are no released contracts in '{folder}' yet. Accept all of them first, without a name.");

        var packages = Packages();
        RefuseUnknown(names, packages);
        RefuseAmbiguous(names);
        var written = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var file in current) {
            var released = Released(file.Name);
            if (IsApi(file.Name)) {
                if (Accepts(Api(file.Name))) written[file.Name] = File.ReadAllText(file.Path);
                continue;
            }

            var before = File.Exists(released) ? Read(released) : [];
            var now = Read(file.Path);
            var merged = ContractComparer.Merge(before, now, Blocks(file.Name, before, now), Accepts);
            written[file.Name] = file.Name == StoredFile ? StoredContractSchemaExporter.Write(merged) : ContractComparer.Write(merged);
        }

        foreach (var name in GoneApis().Where(name => Accepts(Api(name)))) written[name] = null;
        return new AcceptedContracts { Changed = Save(written) };

        bool Accepts(ContractIdentity contract) {
            return names.Contains(contract.Name) || names.Contains(contract.Qualified)
                   || (contract.Module is { } module && names.Contains(module) && packages.ContainsKey(module));
        }
    }

    private AcceptedContracts AcceptAll() {
        var written = current.ToDictionary(static file => file.Name, static string? (file) => File.ReadAllText(file.Path), StringComparer.Ordinal);
        foreach (var name in GoneApis()) written[name] = null;
        return new AcceptedContracts { Changed = Save(written) };
    }

    private static IReadOnlyList<ContractChange> Compare(string name, JsonObject released, JsonObject current) {
        if (IsApi(name)) return ContractComparer.CompareHttpApi(ApiName(name), released, current);

        return name == StoredFile
            ? ContractComparer.CompareStored(released, current)
            : ContractComparer.CompareOperations(released, current);
    }

    private static IReadOnlyList<ContractBlock> Blocks(string name, params ReadOnlySpan<JsonObject> documents) {
        return name == StoredFile ? StoredContractBlocks.Of(documents) : OperationContracts.Blocks;
    }

    private void RefuseUnknown(IReadOnlyCollection<string> names, IReadOnlyDictionary<string, string> packages) {
        var known = new HashSet<string>(packages.Keys, StringComparer.Ordinal) { OperationContracts.Prefix, OperationContracts.Vocabulary };
        var qualified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in GoneApis()) Add(Api(name));
        foreach (var file in current)
            if (IsApi(file.Name)) Add(Api(file.Name));
            else
                foreach (var path in new[] { file.Path, Released(file.Name) }.Where(File.Exists)) {
                    var document = Read(path);
                    foreach (var block in Blocks(file.Name, document))
                        foreach (var (name, _) in block.Entries(document))
                            Add(new ContractIdentity(block.Kind, name));
                }

        var unknown = names.Where(name => !known.Contains(name) && !qualified.Contains(name)).ToList();
        if (unknown.Count == 0) return;

        throw new ContractsException(string.Join(" ", unknown.Select(name => {
            var close = CloseNames.To(name, known);
            return $"No contract is named '{name}'."
                   + (close.Count > 0 ? $" Did you mean {string.Join(" or ", close.Select(static other => $"'{other}'"))}?" : "");
        })));

        void Add(ContractIdentity contract) {
            known.Add(contract.Name);
            qualified.Add(contract.Qualified);
        }
    }

    // An operation and a job may have one name, and who takes back the promise of the one has not looked at the other.
    private void RefuseAmbiguous(IReadOnlyCollection<string> names) {
        var ambiguous = SharedNames(Compare()).Where(shared => names.Contains(shared.Key)).ToList();
        if (ambiguous.Count == 0) return;

        throw new ContractsException(string.Join(" ", ambiguous.Select(static shared =>
            $"More than one broken contract is named '{shared.Key}'. Name the one you mean: "
            + $"{string.Join(" or ", shared.Select(static contract => $"'{contract.Qualified}'"))}.")));
    }

    /// <summary>The broken contracts whose name one of another kind has as well, by that name.</summary>
    public static IEnumerable<IGrouping<string, ContractIdentity>> SharedNames(IEnumerable<ContractChange> changes) {
        return changes.Where(static change => change.Level == ContractLevel.Break)
            .Select(static change => change.Contract with { Module = null }).Distinct()
            .GroupBy(static contract => contract.Name, StringComparer.Ordinal).Where(static contracts => contracts.Skip(1).Any());
    }

    // Released documents of HTTP APIs the build no longer writes.
    private IEnumerable<string> GoneApis() {
        var directory = System.IO.Path.Combine(folder, HttpApiFolder);
        if (!Directory.Exists(directory)) return [];

        return Directory.EnumerateFiles(directory, "*.json")
            .Select(static path => HttpApiFolder + System.IO.Path.GetFileName(path))
            .Where(name => current.All(file => file.Name != name))
            .Order(StringComparer.Ordinal);
    }

    private static bool IsApi(string name) {
        return name.StartsWith(HttpApiFolder, StringComparison.Ordinal);
    }

    private static ContractIdentity Api(string name) {
        return new ContractIdentity("HTTP API", ApiName(name));
    }

    private static string ApiName(string name) {
        return System.IO.Path.GetFileNameWithoutExtension(name);
    }

    private string Released(string name) {
        return System.IO.Path.Combine(folder, name);
    }

    private List<string> Save(Dictionary<string, string?> documents) {
        Directory.CreateDirectory(folder);
        var changed = new List<string>();
        foreach (var (name, content) in documents) {
            var path = Released(name);
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            // A checkout may have turned the line endings around; that is no change.
            if (before?.ReplaceLineEndings("\n") == content?.ReplaceLineEndings("\n")) continue;

            changed.Add(name);
            if (content is null) {
                File.Delete(path);
                continue;
            }

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ReplaceLineEndings("\n"), Utf8);
        }

        return changed;
    }

    private static JsonObject Read(string path) {
        try {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                   ?? throw new ContractsException($"'{path}' holds no JSON object.");
        }
        catch (JsonException ex) {
            throw new ContractsException($"'{path}' cannot be read as JSON: {ex.Message}");
        }
    }
}
